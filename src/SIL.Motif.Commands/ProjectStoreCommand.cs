using SIL.Motif.Projection;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.LcmUtils;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Commands;

/// <summary>
/// Runs one verb against a project's paired Motif store, and turns any failure into the CLI's contract.
/// </summary>
/// <remarks>
/// <para>
/// What a verb author would otherwise have to know: that the project file must exist before it can key a
/// workspace, that the schema constant and the product version go into the catalog together, and which
/// exception out of the store means which <see cref="FailureReason"/>. That last one is the real content
/// here — a held database and a malformed row both surface as exceptions thrown far away, and telling
/// them apart decides whether a caller is told to retry.
/// </para>
/// <para>
/// A verb supplies only what it does with an open store. Everything above is settled once.
/// </para>
/// </remarks>
public static class ProjectStoreCommand
{
    private const string PublicationPhaseDataKey = "baselinePublicationPhase";

    /// <summary>Opens the paired store for a project, runs the verb, and translates any failure.</summary>
    /// <param name="fwDataPath">The path to the FieldWorks project data file.</param>
    /// <param name="productVersion">The worker version used for store compatibility checks.</param>
    /// <param name="act">The verb to run against the open project store.</param>
    /// <param name="ownershipPatience">Maximum wait for the creation lock; defaults to 30 seconds.</param>
    /// <param name="timeProvider">The clock used when creating the store, or <see langword="null"/> for system time.</param>
    public static CommandOutcome<T> Run<T>(string fwDataPath, string productVersion,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> act,
        TimeSpan? ownershipPatience = null, TimeProvider? timeProvider = null) where T : class? =>
        RunCore(fwDataPath, productVersion, act, ownershipPatience, timeProvider, retainDatabase: false);

    /// <summary>
    /// As <see cref="Run{T}"/>, and every <see cref="Run{T}"/> the verb makes for the same project on this flow meanwhile
    /// uses this open store instead of opening another, so one Trial enqueue opens its store once.
    /// </summary>
    internal static CommandOutcome<T> RunShared<T>(string fwDataPath, string productVersion,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> act) where T : class? =>
        RunCore(fwDataPath, productVersion, act, null, null, retainDatabase: false, share: true);

    /// <summary>Counts the stores a flow opened and the time they took, for the pre-queue receipt.</summary>
    internal sealed class OpenTally
    {
        private readonly List<string> _reasons = [];
        private int _shared;
        private long _openTicks;

        internal void Opened(long ticks, string reason)
        {
            lock (_reasons)
            {
                _reasons.Add(reason);
                _openTicks += ticks;
            }
        }

        internal void Shared() => Interlocked.Increment(ref _shared);

        internal int Opens
        {
            get { lock (_reasons) return _reasons.Count; }
        }

        internal double OpenSeconds
        {
            get { lock (_reasons) return _openTicks / (double)System.Diagnostics.Stopwatch.Frequency; }
        }

        internal string Describe()
        {
            lock (_reasons)
                return string.Create(CultureInfo.InvariantCulture,
                    $"store opens {_reasons.Count} in {TimeSpan.FromTicks(_openTicks * TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency).TotalSeconds:0.000} s, shared {Volatile.Read(ref _shared)}; opened: {string.Join("; ", _reasons)}");
        }
    }

    private sealed record ActiveStore(string FullFwDataPath, Version WorkerVersion, TimeProvider? Clock, MotifDatabase Database, ProjectLocator Project)
    {
        // Set before the owner disposes the store; a late task still sees the entry.
        private volatile bool _closed;

        public bool Closed => _closed;

        public void Close() => _closed = true;
    }

    private static readonly AsyncLocal<ActiveStore?> Active = new();

    // Why a run opened its own store, for the pre-queue receipt.
    private static string OpenReason(bool plain, bool share, bool retain, ProjectLocator project,
        string productVersion, TimeProvider? clock) =>
        (!plain ? retain ? "retained session" : "custom patience"
            : Active.Value is not { } active ? share ? "outermost run" : "no enclosing shared run"
            : active.Closed ? "enclosing run closed"
            : !string.Equals(active.FullFwDataPath, project.FullFwDataPath, StringComparison.Ordinal) ? "another project"
            : active.WorkerVersion != ParseVersion(productVersion) ? "other worker version"
            : !ReferenceEquals(active.Clock, clock) ? "other clock"
            : "unexplained") + " (thread " + Environment.CurrentManagedThreadId + ")";
    private static readonly AsyncLocal<OpenTally?> Tally = new();

    /// <summary>Starts counting this flow's store opens.</summary>
    internal static OpenTally BeginOpenTally() => Tally.Value = new OpenTally();

    /// <summary>Reads a validated existing project store without creating or upgrading it.</summary>
    /// <typeparam name="T">The successful result type.</typeparam>
    /// <param name="fwDataPath">The path to the FieldWorks project data file.</param>
    /// <param name="absent">The outcome returned when the paired Motif store does not exist.</param>
    /// <param name="read">The read operation against a read-only database boundary.</param>
    /// <returns>The read operation's outcome, or <paramref name="absent"/> when the store is missing.</returns>
    /// <remarks>Connections use SQLite read-only mode, and the boundary holds an existing-use lease.</remarks>
    public static CommandOutcome<T> ReadExisting<T>(string fwDataPath, CommandOutcome<T> absent,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> read) where T : class?
        => ReadExistingCore(fwDataPath, absent, read, retainDatabase: false);

    /// <summary>A successful read session owns its existing-store lease until the session is disposed.</summary>
    internal static CommandOutcome<T> OpenExistingReadOnlySession<T>(string fwDataPath, CommandOutcome<T> absent,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> read) where T : class?
        => ReadExistingCore(fwDataPath, absent, read, retainDatabase: true);

    private static CommandOutcome<T> ReadExistingCore<T>(string fwDataPath, CommandOutcome<T> absent,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> read, bool retainDatabase) where T : class?
    {
        ArgumentNullException.ThrowIfNull(absent);
        ArgumentNullException.ThrowIfNull(read);
        var located = LocateProject(fwDataPath);
        if (!located.Succeeded) return CommandOutcome<T>.Refused(located.Refusal!);
        var project = located.Value!;
        var path = ProjectDatabaseCatalog.DatabasePathFor(project);
        return RunOperation(fwDataPath, () =>
        {
            if (!MotifDatabase.Exists(path, project)) return absent;
            using var named = PanGlossSlotWait.NameProject(project.FullFwDataPath);
            var database = MotifDatabase.OpenExistingReadOnly(path, project);
            var transferred = false;
            try
            {
                var outcome = read(database, project);
                transferred = retainDatabase && outcome.Succeeded;
                return outcome;
            }
            finally
            {
                if (!transferred) database.Dispose();
            }
        });
    }

    /// <summary>
    /// For a verb that may write and works on the store's files: finishes an upgrade left beside a missing store, and
    /// returns the refusal for one that cannot be finished.
    /// </summary>
    internal static CommandOutcome<T>? Unfinished<T>(ProjectLocator project, string storePath, out bool exists)
        where T : class?
    {
        var found = false;
        var outcome = RunOperation<object>(project.FullFwDataPath, () =>
        {
            MotifDatabase.FinishUnfinishedUpgrade(storePath, project);
            found = MotifDatabase.Exists(storePath, project);
            return CommandOutcome<object>.Success(new object());
        });
        exists = found;
        return outcome.Succeeded ? null : CommandOutcome<T>.Refused(outcome.Refusal!);
    }

    private static readonly object CurrentStoreAbsent = new();

    /// <summary>
    /// Brings an existing store to the current schema the way a writing verb's open does (a fresh store that keeps
    /// the Proposals and Receipts), and says what it found. A project with no store is left without one.
    /// </summary>
    internal static CommandOutcome<StoreOpenState> OpenAndUpgradeStore(string fwDataPath, string productVersion,
        bool deleteSavedResults = false)
    {
        var located = LocateProject(fwDataPath);
        if (!located.Succeeded) return CommandOutcome<StoreOpenState>.Refused(located.Refusal!);
        var current = new StoreOpenState(StoreOpenState.Current, ToSchema: MotifSchema.CurrentSchema);
        var probe = ReadExistingCore<object>(fwDataPath, CommandOutcome<object>.Success(CurrentStoreAbsent),
            (_, _) => CommandOutcome<object>.Success(new object()), retainDatabase: false);
        if (probe.Succeeded)
            return CommandOutcome<StoreOpenState>.Success(
                ReferenceEquals(probe.Value, CurrentStoreAbsent) ? new StoreOpenState(StoreOpenState.Absent) : current);
        var refusal = probe.Refusal!;
        if (refusal.Code != RefusalCodes.StoreOtherVersion || !refusal.Facts.ContainsKey(RefusalFactNames.StoreUpgradable))
        {
            // A moved store still gets its receipt, so that the restore the refusal names works.
            if (refusal.Code == RefusalCodes.StoreOtherVersion)
                _ = Unfinished<StoreOpenState>(located.Value!, ProjectDatabaseCatalog.DatabasePathFor(located.Value!), out _);
            return CommandOutcome<StoreOpenState>.Refused(refusal);
        }
        using var notices = StoreUpgradeNotices.Begin();
        using var request = StoreUpgradeRequest.Allow(deleteSavedResults);
        var upgraded = Run<object>(fwDataPath, productVersion, (_, _) => CommandOutcome<object>.Success(new object()));
        if (!upgraded.Succeeded) return CommandOutcome<StoreOpenState>.Refused(upgraded.Refusal!);
        var notice = notices.Notices.LastOrDefault();
        return CommandOutcome<StoreOpenState>.Success(new StoreOpenState(StoreOpenState.Upgraded, notice?.FromSchema,
            MotifSchema.CurrentSchema));
    }

    /// <summary>
    /// The pre-check a writing path inside a Read-class action must pass before it may open with <see cref="Run{T}"/>.
    /// </summary>
    /// <param name="fwDataPath">The path to the FieldWorks project data file.</param>
    /// <param name="absent">The outcome for a missing store, built from the located project.</param>
    /// <returns>
    /// The outcome to return when the store is missing, empty, older, newer or unreadable, so nothing is created or
    /// upgraded; <see langword="null"/> when the store is current and the writing path may run.
    /// </returns>
    /// <param name="holdsInputs">
    /// Optional read-only check run against the current store; returns the outcome to give when the store does not
    /// hold what the writing path needs, or <see langword="null"/> when it does.
    /// </param>
    public static CommandOutcome<T>? RefuseUnlessStoreIsCurrent<T>(string fwDataPath,
        Func<ProjectLocator, CommandOutcome<T>> absent,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>?>? holdsInputs = null) where T : class?
    {
        ArgumentNullException.ThrowIfNull(absent);
        var located = LocateProject(fwDataPath);
        if (!located.Succeeded) return CommandOutcome<T>.Refused(located.Refusal!);
        CommandOutcome<T>? missingInput = null;
        var probe = ReadExistingCore<object>(fwDataPath, CommandOutcome<object>.Success(CurrentStoreAbsent),
            (database, project) =>
            {
                missingInput = holdsInputs?.Invoke(database, project);
                return CommandOutcome<object>.Success(new object());
            }, retainDatabase: false);
        if (!probe.Succeeded) return CommandOutcome<T>.Refused(probe.Refusal!);
        return ReferenceEquals(probe.Value, CurrentStoreAbsent) ? absent(located.Value!) : missingInput;
    }

    /// <summary>A successful result owns the database lease and must release it when its session is disposed.</summary>
    internal static CommandOutcome<T> OpenSession<T>(string fwDataPath, string productVersion,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> act) where T : class? =>
        RunCore(fwDataPath, productVersion, act, null, null, retainDatabase: true);

    /// <summary>Reads a validated existing store without creating or upgrading it.</summary>
    internal static CommandOutcome<T> ReadExisting<T>(string fwDataPath, CommandOutcome<T> absent,
        Func<SqliteConnection, SqliteTransaction, ProjectLocator, CommandOutcome<T>> read) where T : class?
    {
        ArgumentNullException.ThrowIfNull(read);
        var located = LocateProject(fwDataPath);
        if (!located.Succeeded) return CommandOutcome<T>.Refused(located.Refusal!);
        var project = located.Value!;
        var path = ProjectDatabaseCatalog.DatabasePathFor(project);
        return RunOperation(fwDataPath, () =>
        {
            if (!MotifDatabase.Exists(path, project)) return absent;
            try
            {
                return MotifDatabase.ReadExisting(path, project, (connection, transaction) => read(connection, transaction, project));
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is 11 or 26)
            {
                throw new InvalidDataException("The Motif database is corrupt or is not a database.", exception);
            }
            catch (SqliteException exception)
            {
                throw new IOException("The Motif database is unavailable.", exception);
            }
        });
    }

    private static CommandOutcome<T> RunCore<T>(string fwDataPath, string productVersion,
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> act,
        TimeSpan? ownershipPatience, TimeProvider? timeProvider, bool retainDatabase, bool share = false) where T : class?
    {
        ArgumentNullException.ThrowIfNull(act);
        act = MissingBaselineRecapture.Around(act);

        var located = LocateProject(fwDataPath);
        if (!located.Succeeded) return CommandOutcome<T>.Refused(located.Refusal!);
        var project = located.Value!;

        // An enclosing shared run for this project and version already holds the store; its owner disposes it.
        var plain = !retainDatabase && ownershipPatience is null;
        // The system clock is the default clock, so naming it changes nothing.
        var clock = ReferenceEquals(timeProvider, TimeProvider.System) ? null : timeProvider;
        if (plain && Active.Value is { Closed: false } active &&
            string.Equals(active.FullFwDataPath, project.FullFwDataPath, StringComparison.Ordinal) &&
            active.WorkerVersion == ParseVersion(productVersion) && ReferenceEquals(active.Clock, clock))
        {
            Tally.Value?.Shared();
            return RunOperation(fwDataPath, () => act(active.Database, active.Project));
        }

        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, ParseVersion(productVersion));
        MotifDatabase database;
        var openStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            database = catalog.OpenOwned(project, ownershipPatience, timeProvider);
            Tally.Value?.Opened(System.Diagnostics.Stopwatch.GetTimestamp() - openStarted,
                OpenReason(plain, share, retainDatabase, project, productVersion, clock));
        }
        catch (MotifStoreLockException exception)
        {
            return CommandOutcome<T>.Refused(NamingHolders(
                new Refusal("project.busy", FailureReason.Busy, "The project store is in use.",
                    OperationFacts(fwDataPath, exception)), ProjectDatabaseCatalog.DatabasePathFor(project)));
        }
        catch (MotifStoreUpgradeFailedException exception)
        {
            return CommandOutcome<T>.Refused(UpgradeFailedRefusal(exception, fwDataPath));
        }
        catch (IOException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.store-io", fwDataPath));
        }
        catch (UnauthorizedAccessException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.store-io", fwDataPath));
        }
        catch (MotifStoreVersionException exception) when (exception.WouldDelete is { } saved)
        {
            var facts = VersionFacts(exception, fwDataPath);
            facts["fromSchema"] = exception.FromSchema.ToString(CultureInfo.InvariantCulture);
            facts["toSchema"] = MotifSchema.CurrentSchema.ToString(CultureInfo.InvariantCulture);
            facts["jobs"] = saved.Jobs.ToString(CultureInfo.InvariantCulture);
            facts["assessments"] = saved.Assessments.ToString(CultureInfo.InvariantCulture);
            facts["wordResults"] = saved.WordResults.ToString(CultureInfo.InvariantCulture);
            facts["reviewReports"] = saved.ReviewReports.ToString(CultureInfo.InvariantCulture);
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.StoreUpgradeDeletesResults, FailureReason.Refused,
                exception.Message, facts));
        }
        catch (MotifStoreVersionException exception)
        {
            return CommandOutcome<T>.Refused(new Refusal("store.other-version", FailureReason.Refused,
                exception.Message, VersionFacts(exception, fwDataPath)));
        }
        catch (NotSupportedException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.store-io", fwDataPath));
        }
        catch (InvalidDataException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.store-io", fwDataPath));
        }

        using var named = PanGlossSlotWait.NameProject(project.FullFwDataPath);
        var transferred = false;
        var enclosing = Active.Value;
        var published = share && plain
            ? new ActiveStore(project.FullFwDataPath, ParseVersion(productVersion), clock, database, project) : null;
        if (published is not null) Active.Value = published;
        try
        {
            var outcome = RunOperation(fwDataPath, () =>
            {
                // A command that was killed left its job running; the next one that writes records it.
                SIL.Motif.Worker.Jobs.InCommandClaim.RecordAbandoned(database);
                return act(database, project);
            });
            transferred = retainDatabase && outcome.Succeeded;
            return outcome;
        }
        finally
        {
            if (published is not null)
            {
                published.Close();
                Active.Value = enclosing;
            }
            if (!transferred) database.Dispose();
        }
    }

    internal static CommandOutcome<T> RunOperation<T>(string fwDataPath,
        Func<CommandOutcome<T>> operation) where T : class?
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        ArgumentNullException.ThrowIfNull(operation);
        return RunOperationOnce(fwDataPath, operation);
    }

    private static CommandOutcome<T> RunOperationOnce<T>(string fwDataPath,
        Func<CommandOutcome<T>> operation) where T : class?
    {
        try
        {
            return operation();
        }
        catch (AssessmentExpiredException exception)
        {
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.AssessmentExpired,
                FailureReason.NotFound, exception.Message, Fact(fwDataPath)));
        }
        catch (ProjectConfigurationException exception)
        {
            return CommandOutcome<T>.Refused(Queries.ProjectWorkLimit.InvalidConfiguration(fwDataPath, exception));
        }
        catch (ProjectBaselineBusyException)
        {
            return CommandOutcome<T>.Refused(new Refusal("project.busy", FailureReason.Busy,
                "Another Motif task is using this project's Baseline. Try again in a moment.", Fact(fwDataPath)));
        }
        catch (ProjectStartupBusyException failure)
        {
            return CommandOutcome<T>.Refused(failure.ToRefusal());
        }
        catch (ProjectWritingSystemsUnavailableException failure)
        {
            return CommandOutcome<T>.Refused(WritingSystemRefusal(failure, fwDataPath));
        }
        catch (WritingSystemLibraryException exception)
        {
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.ProjectWritingSystemLibrary,
                FailureReason.Refused, exception.Message, Fact(fwDataPath)));
        }
        catch (ProjectSavingException)
        {
            return CommandOutcome<T>.Refused(new Refusal("change.project-saving", FailureReason.Busy,
                "FieldWorks is saving the project. Try again in a moment.", Fact(fwDataPath)));
        }
        catch (LcmFileLockedException)
        {
            return CommandOutcome<T>.Refused(new Refusal("project.in-use", FailureReason.Busy,
                ProjectInUseMessage(fwDataPath, "continue with this command"), Fact(fwDataPath)));
        }
        catch (ProjectModelOlderException exception)
        {
            return CommandOutcome<T>.Refused(ProjectLeaseRefusal.OlderModel(fwDataPath, exception));
        }
        catch (LcmInitializationException exception)
        {
            return CommandOutcome<T>.Refused(new Refusal("project.unloadable", FailureReason.Refused,
                "Motif could not read the project.", OperationFacts(fwDataPath, exception)));
        }
        catch (SIL.Motif.Host.Baselines.BaselineFolderMissingException)
        {
            return CommandOutcome<T>.Refused(Queries.BaselineMissingRefusal.ForProject(fwDataPath));
        }
        catch (BaselineSummaryMissingException exception)
        {
            return CommandOutcome<T>.Refused(new Refusal("store.inconsistent", FailureReason.StoreInconsistent,
                "Motif could not read the project store.", OperationFacts(fwDataPath, exception)));
        }
        catch (ContractParseException exception)
        {
            var facts = OperationFacts(fwDataPath, exception);
            facts["exceptionDetail"] = DroppedGrammarClassifier.BoundMessage(exception.Message);
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.ProposalUnreadable, FailureReason.Refused,
                ProjectOpenCommand.UnreadableContentMessage(exception), facts));
        }
        catch (MotifStoreUpgradeFailedException exception)
        {
            return CommandOutcome<T>.Refused(UpgradeFailedRefusal(exception, fwDataPath));
        }
        catch (MotifStoreLockException exception)
        {
            return CommandOutcome<T>.Refused(new Refusal("project.busy", FailureReason.Busy, "The project store is in use.",
                OperationFacts(fwDataPath, exception)));
        }
        catch (IOException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.operation-io", fwDataPath));
        }
        catch (UnauthorizedAccessException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.operation-io", fwDataPath));
        }
        catch (NotSupportedException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.operation-io", fwDataPath));
        }
        catch (InvalidDataException exception)
        {
            return CommandOutcome<T>.Refused(StoreRefusal(exception, "project.operation-io", fwDataPath));
        }
    }

    private static Dictionary<string, string> Fact(string fwDataPath) =>
        new(StringComparer.Ordinal) { ["fwDataPath"] = fwDataPath };

    private const string StorageFailureMessage = "The project could not access required storage.";

    // BUSY, LOCKED, PROTOCOL and IOERR clear when storage recovers, so a caller may retry them.
    internal static Refusal StoreRefusal(Exception exception, string ioCode, string fwDataPath) => exception switch
    {
        MotifStoreUpgradeFailedException failure => UpgradeFailedRefusal(failure, fwDataPath),
        MotifStoreVersionException version => new Refusal(
            "store.other-version", FailureReason.Refused, version.Message, VersionFacts(version, fwDataPath)),
        IOException { InnerException: SqliteException sqlite }
            when SqliteConnections.IsBusy(sqlite) || sqlite.SqliteErrorCode == 10 => new Refusal(
            ioCode, FailureReason.Busy, StorageFailureMessage, OperationFacts(fwDataPath, exception)),
        IOException io when IsProjectFileSharingViolation(io, fwDataPath) => new Refusal(
            ioCode, FailureReason.Busy,
            $"The project file '{Path.GetFileName(fwDataPath)}' is in use by another process. Try again in a moment.",
            OperationFacts(fwDataPath, exception)),
        FileNotFoundException { FileName: { } lockPath } when lockPath.EndsWith(".use.lock", StringComparison.Ordinal) => new Refusal(
            ioCode, FailureReason.Refused, StorageFailureMessage, MissingLockFacts(fwDataPath, exception, lockPath)),
        IOException or UnauthorizedAccessException => new Refusal(
            ioCode, FailureReason.Refused, StorageFailureMessage, OperationFacts(fwDataPath, exception)),
        NotSupportedException => new Refusal(
            "store.unsupported", FailureReason.Refused, "Motif cannot use this project store.", OperationFacts(fwDataPath, exception)),
        InvalidDataException { InnerException: SqliteException sqlite } when SqliteConnections.IsBusy(sqlite) => new Refusal(
            ioCode, FailureReason.Busy, StorageFailureMessage, OperationFacts(fwDataPath, exception)),
        InvalidDataException => StoreProjectMismatch.TryRead(exception, out var storePath, out var registered)
            ? OtherProjectRefusal(exception, storePath, registered, fwDataPath)
            : new Refusal("store.inconsistent", FailureReason.StoreInconsistent, "Motif could not read the project store.",
                OperationFacts(fwDataPath, exception)),
        _ => throw new ArgumentOutOfRangeException(nameof(exception), exception.GetType(),
            "The exception is not a recognized project-store failure."),
    };

    /// <summary>The store.other-version refusal for <paramref name="version"/>, with its facts.</summary>
    internal static Refusal VersionRefusal(MotifStoreVersionException version, string fwDataPath) =>
        new("store.other-version", FailureReason.Refused, version.Message, VersionFacts(version, fwDataPath));

    /// <summary>The store.upgrade-failed refusal for <paramref name="failure"/>: the store, the step and the backup.</summary>
    internal static Refusal UpgradeFailedRefusal(MotifStoreUpgradeFailedException failure, string fwDataPath)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fwDataPath"] = fwDataPath,
            [RefusalFactNames.StorePath] = failure.StorePath,
            [RefusalFactNames.FailedStep] = failure.Step,
            ["fromSchema"] = failure.FromSchema.ToString(CultureInfo.InvariantCulture),
            ["toSchema"] = failure.ToSchema.ToString(CultureInfo.InvariantCulture),
            ["exceptionDetail"] = failure.InnerException?.Message ?? failure.Message,
        };
        if (failure.Backup is { } backup)
        {
            facts[RefusalFactNames.BackupPath] = backup.Directory;
            facts["backupReceiptPath"] = backup.ReceiptPath;
        }
        return new Refusal(RefusalCodes.StoreUpgradeFailed, FailureReason.Refused, failure.Message, facts);
    }

    private static bool IsProjectFileSharingViolation(IOException exception, string fwDataPath)
    {
        if (!ProjectFileHeldException.IsSharingViolation(exception) &&
            !ProjectFileHeldException.MentionsSharingViolation(exception))
            return false;
        var detail = exception.ToString();
        return detail.Contains(".fwdata", StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrEmpty(fwDataPath) &&
                detail.Contains(Path.GetFileName(fwDataPath), StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> VersionFacts(MotifStoreVersionException version, string fwDataPath)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fwDataPath"] = fwDataPath,
            [RefusalFactNames.StorePath] = version.StorePath,
        };
        if (version.Upgradable) facts[RefusalFactNames.StoreUpgradable] = "true";
        if (version.Newer) facts[RefusalFactNames.StoreNewer] = "true";
        return facts;
    }

    // The store is not adopted: it names the original's Baseline files.
    private static Refusal OtherProjectRefusal(
        Exception exception, string storePath, string registeredProjectPath, string fwDataPath)
    {
        var facts = OperationFacts(fwDataPath, exception);
        facts[RefusalFactNames.StorePath] = storePath;
        facts[RefusalFactNames.RegisteredProjectPath] = registeredProjectPath;
        return new Refusal("store.other-project", FailureReason.Refused,
            $"The Motif file '{Path.GetFileName(storePath)}' beside this project belongs to the project " +
            $"'{registeredProjectPath}', so this project was copied or moved. Motif does not share it. " +
            "Do not delete it: it may hold the only copy of that project's Proposals. While Motif is closed, move it " +
            "aside to give this project its own. The Proposals stay in that file and are not available in this project " +
            "until it is put back beside the project it belongs to. Or copy the project again without its '.motif.db' file. " +
            "If this is the same project at a new path, run 'motif store relocate --project <this project> " +
            "--confirm \"" + StoreRelocateCommand.ConfirmationPhrase + "\"' to point the store at it.", facts);
    }

    private static Dictionary<string, string> MissingLockFacts(string fwDataPath, Exception exception, string lockPath)
    {
        var facts = OperationFacts(fwDataPath, exception);
        facts[RefusalFactNames.StoreLockMissing] = lockPath;
        return facts;
    }

    /// <summary>
    /// Adds the runner that has <paramref name="storePath"/> open to a busy refusal: its pid, build and root as facts,
    /// and the command that stops it in the message. The refusal is unchanged when no live runner is recorded.
    /// </summary>
    internal static Refusal NamingHolders(Refusal refusal, string storePath)
    {
        var holders = StoreHolder.ReadLive(storePath);
        if (holders.Count == 0) return refusal;
        var first = holders[0];
        var facts = new Dictionary<string, string>(refusal.Facts, StringComparer.Ordinal)
        {
            ["holderPid"] = first.Pid.ToString(CultureInfo.InvariantCulture),
            ["holderBuild"] = first.Build,
            ["holderRoot"] = first.Root,
            ["holderStartedUtc"] = first.StartedUtc,
            ["holderPids"] = string.Join(",", holders.Select(holder => holder.Pid)),
        };
        var target = refusal.Facts.TryGetValue("fwDataPath", out var fwDataPath) ? "\"" + fwDataPath + "\"" : "<fwdata>";
        var message = refusal.Message + " It is held by the background runner pid " + first.Pid + " (build " + first.Build +
            ", worker root " + first.Root + (holders.Count > 1 ? "; " + (holders.Count - 1) + " more also hold it" : "") +
            "). Stop it with `motif worker stop --project " + target + "`, or wait for it to go idle.";
        return new Refusal(refusal.Code, refusal.Reason, message, facts, refusal.ParserDiagnostic);
    }

    internal static Dictionary<string, string> OperationFacts(string fwDataPath, Exception exception)
    {
        var facts = Fact(fwDataPath);
        facts["exceptionDetail"] = exception.Message;
        AddPublicationFacts(facts, exception);
        return facts;
    }

    internal static void AddPublicationFacts(Dictionary<string, string> facts, Exception exception)
    {
        if (exception.Data[PublicationPhaseDataKey] is not string phase)
            return;

        facts["baselinePublicationPhase"] = phase;
        facts["exceptionHResult"] = "0x" + exception.HResult.ToString("X8", CultureInfo.InvariantCulture);
        facts["exceptionType"] = exception.GetType().FullName ?? exception.GetType().Name;
    }

    /// <summary>Gives the caller an actionable message after a live-project lock refusal (ADR 0017).</summary>
    internal static string ProjectInUseMessage(string fwDataPath, string verb) =>
        $"Cannot {verb}: the project '{Path.GetFileNameWithoutExtension(fwDataPath)}' is in use by " +
        "another program — most likely FieldWorks, or another Motif command that has not finished. " +
        "Only one program may hold a FieldWorks project at a time, and Motif takes the same lock " +
        "FieldWorks does. Close the other program and try again.";

    /// A malformed product version must not stop a verb; the compatibility floor it feeds is a lower bound.
    internal static Version ParseVersion(string productVersion) =>
        MotifProductVersion.CompatibilityVersion(productVersion);

    /// The file must exist: an unresolvable path would key a second, empty workspace instead of the real one.
    /// <summary>
    /// The setup refusal for a project whose writing system cannot be loaded, explained for
    /// <paramref name="fwDataPath"/> when the caller named one, so a failure met in a private copy names the
    /// project's own <c>WritingSystemStore</c>. The facts retain the store and repository, and the message gives a remedy.
    /// </summary>
    public static Refusal WritingSystemRefusal(ProjectWritingSystemsUnavailableException failure, string? fwDataPath)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var exception = string.IsNullOrWhiteSpace(fwDataPath) ? failure : failure.ForProject(fwDataPath);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["projectWritingSystemStore"] = exception.ProjectStore,
        };
        if (!string.IsNullOrWhiteSpace(fwDataPath)) facts["fwDataPath"] = fwDataPath;
        if (exception.WritingSystem is { } tag) facts["writingSystem"] = tag;
        if (exception.Repository is { } repository) facts["writingSystemRepository"] = repository;
        facts["exceptionDetail"] = exception.Message;
        return new Refusal("project.writing-system-missing", FailureReason.Refused,
            "The project's WritingSystemStore is unavailable. Open the project once in FieldWorks to write its writing systems.", facts);
    }

    /// <summary>
    /// The refusal for a Draft step that could not get the project database's write lock before the busy timeout.
    /// Only a step that writes once, so that the failed write means nothing was saved, may return it: it tells the
    /// caller to retry.
    /// </summary>
    public static Refusal BusyBeforeSave(string fwDataPath) => new("project.busy", FailureReason.Busy,
        "Another Motif task is writing to this project's data. Try again in a moment.", Fact(fwDataPath));

    internal static CommandOutcome<ProjectLocator> LocateProject(string fwDataPath)
    {
        try
        {
            return CommandOutcome<ProjectLocator>.Success(Locate(fwDataPath));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException)
        {
            return CommandOutcome<ProjectLocator>.Refused(new Refusal(
                exception is FileNotFoundException ? "project.not-found" : "project.invalid",
                FailureReason.InvalidArgument, exception is FileNotFoundException
                    ? $"Project file not found: '{Path.GetFileName(fwDataPath)}'."
                    : "The project path is invalid.", OperationFacts(fwDataPath, exception)));
        }
    }

    internal static ProjectLocator Locate(string fwDataPath)
    {
        var full = MachineScope.FullPath(fwDataPath);
        if (!File.Exists(full))
            throw new FileNotFoundException("Project file not found: '" + Path.GetFileName(full) + "'.", full);
        return new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
    }
}

internal sealed class ProjectSavingException : Exception { }
internal sealed class ProjectBaselineBusyException : Exception { }
