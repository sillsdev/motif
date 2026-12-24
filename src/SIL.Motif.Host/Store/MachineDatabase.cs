using SIL.Motif.Host;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>Represents one process's connection boundary onto the machine store.</summary>
/// <remarks>
/// One machine store exists per logged-in user, in the worker root, holding <c>KnownProjects</c>, nothing that belongs to any one project. A thin wrapper over
/// <see cref="MotifSqliteStore"/>, sharing its open-and-create ceremony and connection lifecycle with
/// <see cref="MotifDatabase"/>; this type owns only the <see cref="MachineSchema"/> descriptor and its own
/// path resolution.
/// </remarks>
public sealed class MachineDatabase : IDisposable
{
    private const string DatabaseName = MotifDataPaths.MachineDatabaseFileName;

    private readonly MotifSqliteStore _store;

    private MachineDatabase(MotifSqliteStore store) => _store = store;

    /// <summary>Opens and owns the machine store at <c>&lt;root&gt;/motif.db</c>, creating it if absent.</summary>
    /// <param name="root">The worker root this installation uses for the logged-in user.</param>
    /// <returns>An owned database boundary whose connections are configured for worker use.</returns>
    /// <exception cref="InvalidDataException">The file identity or schema generation is invalid.</exception>
    /// <exception cref="NotSupportedException">The schema generation is newer than this build understands.</exception>
    public static MachineDatabase Open(string root) => Open(root, null);

    /// <summary>Opens the machine store with a clock that names a rebuild's backup folder, for tests.</summary>
    internal static MachineDatabase Open(string root, TimeProvider? clock)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A worker root is required.", nameof(root));

        var path = Path.Combine(root, DatabaseName);
        return new MachineDatabase(MotifSqliteStore.Open(path, Describe(path, clock)));
    }

    /// <summary>
    /// Opens the machine store at <c>&lt;root&gt;/motif.db</c> for reads only: nothing is created, upgraded, rebuilt or backed up.
    /// </summary>
    /// <exception cref="FileNotFoundException">There is no machine store under <paramref name="root"/>.</exception>
    /// <exception cref="InvalidDataException">The file is not a valid machine store, or has not been initialized.</exception>
    /// <exception cref="NotSupportedException">The store is at another schema generation than this build writes.</exception>
    public static MachineDatabase OpenExistingReadOnly(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A worker root is required.", nameof(root));
        var path = Path.Combine(root, DatabaseName);
        if (!Exists(root)) throw new FileNotFoundException("The machine store does not exist.", path);
        return new MachineDatabase(MotifSqliteStore.OpenExistingReadOnly(path, Describe(path, null)));
    }

    /// <summary>Whether the machine store is there; refuses, naming what to run, when a stopped upgrade left it elsewhere.</summary>
    public static bool Exists(string root)
    {
        var path = Path.Combine(root, DatabaseName);
        return MotifSqliteStore.Exists(path, Describe(path, null));
    }

    private static MotifSqliteStoreDescriptor Describe(string path, TimeProvider? clock) =>
        new MotifSqliteStoreDescriptor
        {
            Name = "Motif machine database",
            ApplicationId = MachineSchema.ApplicationId,
            CurrentSchema = MachineSchema.CurrentSchema,
            ValidateSchema = MachineSchema.ValidateSchema,
            Create = MachineSchema.Create,
            // Rebuilt after a backup; KnownProjects.ProjectTag is authored and carried.
            RebuildOlder = true,
            CarryAfterRebuild = CarryKnownProjects,
            CarriedTables = ["KnownProjects"],
            NoticeName = "machine store",
            BackUp = _ => BackUpBeforeRebuild(path, clock),
            Retain = safety => StoreBackupRetention.Prune(
                Path.GetDirectoryName(safety.Directory)!, StoreBackups.PreUpgrade, safety.Directory, MachineSchema.CurrentSchema)
        };

    /// <summary>The folder that holds the machine store's pre-upgrade backups, beside <c>motif.db</c>.</summary>
    public static string BackupsRoot(string root) => Path.Combine(MachineScope.FullPath(root), DatabaseName + "-backups");

    // Copies the held store into motif.db-backups/pre-upgrade-schemaN-time, receipt last, and reads the copy back.
    private static StoreSafetyBackup BackUpBeforeRebuild(string path, TimeProvider? clock)
    {
        path = MachineScope.FullPath(path);
        var now = clock?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var schema = ReadSchema(path);
        var name = $"{StoreBackups.PreUpgrade}-schema{schema.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{StoreBackups.Stamp(now)}";
        var backups = BackupsRoot(Path.GetDirectoryName(path)!);
        var destination = Path.Combine(backups, name);
        for (var n = 2; Directory.Exists(destination); n++)
            destination = Path.Combine(backups, name + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            Directory.CreateDirectory(destination);
            var copy = Path.Combine(destination, StoreBackups.StoreName);
            using (var source = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 30 }.ToString()))
            {
                source.Open();
                using (var checkpoint = source.CreateCommand())
                {
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    checkpoint.ExecuteNonQuery();
                }
                using var target = new MotifSqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = copy, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
                target.Open();
                source.BackupDatabase(target);
                using var journal = target.CreateCommand();
                journal.CommandText = "PRAGMA journal_mode = DELETE;";
                journal.ExecuteNonQuery();
            }
            if (ReadSchema(copy) != schema) throw new InvalidDataException("The backup's store is not at the schema that was backed up.");
            var (bytes, sha) = StoreBackups.Measure(copy);
            var receiptPath = Path.Combine(destination, StoreBackups.ReceiptName);
            var receipt = new
            {
                kind = "machine-store",
                schemaVersion = schema,
                productVersion = MotifProductVersion.CurrentText,
                createdUtc = now,
                files = new[] { new { role = "store", name = StoreBackups.StoreName, bytes, sha256 = sha } }
            };
            File.WriteAllText(receiptPath + ".tmp", System.Text.Json.JsonSerializer.Serialize(receipt, StoreBackups.ReceiptOptions));
            File.Move(receiptPath + ".tmp", receiptPath, overwrite: true);
            return new StoreSafetyBackup(destination, receiptPath);
        }
        catch
        {
            StoreBackups.Discard(destination);
            throw;
        }
    }

    // Copies every KnownProjects row for the columns both schemas have.
    private static StoreCarryResult? CarryKnownProjects(SqliteConnection target, string backupStore)
    {
        using var source = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = backupStore, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        source.Open();
        var oldColumns = Columns(source, "KnownProjects");
        var shared = Columns(target, "KnownProjects").Where(oldColumns.Contains).ToArray();
        if (shared.Length == 0) return null;
        var list = string.Join(", ", shared.Select(column => "\"" + column + "\""));
        using var read = source.CreateCommand();
        read.CommandText = "SELECT " + list + " FROM KnownProjects;";
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            using var insert = target.CreateCommand();
            insert.CommandText = "INSERT INTO KnownProjects (" + list + ") VALUES (" +
                string.Join(", ", shared.Select((_, i) => "$p" + i)) + ");";
            for (var i = 0; i < shared.Length; i++) insert.Parameters.AddWithValue("$p" + i, reader.GetValue(i));
            insert.ExecuteNonQuery();
        }
        return null;
    }

    private static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('" + table + "');";
        using var reader = command.ExecuteReader();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static int ReadSchema(string path)
    {
        using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Opens a configured connection while this process owns the database.</summary>
    public SqliteConnection OpenConnection() => _store.OpenConnection();

    /// <summary>Gets the fully resolved path of the owned machine database.</summary>
    public string FullPath => _store.FullPath;

    internal int TrackedConnectionCount => _store.TrackedConnectionCount;

    /// <summary>Closes this process's connections. Nothing is released for anyone else.</summary>
    public void Dispose() => _store.Dispose();
}
