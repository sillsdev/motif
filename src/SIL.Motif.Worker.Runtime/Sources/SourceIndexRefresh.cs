using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Sources;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Worker.Sources;

/// <summary>Queues derived Source work and publishes complete generations away from Apply and Read commands.</summary>
public static class SourceIndexRefresh
{
    public const string JobKind = "source-index";
    internal static readonly AsyncLocal<Action<string>?> PassageTokenized = new();
    private const int MaxAutomaticRequeues = 2;
    private enum RefreshRequest { Explicit, Retry, Reconcile }
    private enum SourceIndexFailureReason { Busy, Timeout, PermanentIo }

    /// <summary>Marks old generations pending and queues a durable refresh without reading or tokenizing Source text.</summary>
    public static void Enqueue(MotifDatabase database, IReadOnlyList<SourceListEntry>? sources = null) =>
        Enqueue(database, RefreshRequest.Explicit, sources);

    /// <summary>Queues a refresh unless one is already queued or running.</summary>
    public static void EnqueueUnlessWaiting(MotifDatabase database) => Enqueue(database, RefreshRequest.Reconcile);

    private static bool Enqueue(MotifDatabase database, RefreshRequest request,
        IReadOnlyList<SourceListEntry>? sources = null)
    {
        var projectKey = ProjectWorkspaceKey.Compute(database.Project);
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var input = "{}";
            if (request == RefreshRequest.Retry)
            {
                if (NextRetry(connection, transaction, projectKey) is not { } retry) return false;
                input = JsonSerializer.Serialize(new { sourceIndexRetry = retry });
            }
            if (request == RefreshRequest.Reconcile && !CanReconcile(connection, projectKey, transaction)) return false;
            MarkPendingCore(connection, transaction, sources, deferred: false);
            var now = JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);
            new JobRepository(database).CreateInTransaction(connection, transaction,
                new JobRecord(CanonicalId.FromGuid(Guid.NewGuid()).Value, projectKey, JobKind, JobStatus.Queued, 1,
                    input, null, now, now, null, null));
            transaction.Commit();
        }
        return true;
    }

    /// <summary>Lets a test make the foreground build fail or throw; null runs the real build.</summary>
    internal static AsyncLocal<Func<JobOutcome>?> ForegroundBuildForTest { get; } = new();

    /// <summary>
    /// Builds the Source index inside a foreground-only command, so nothing is queued and nothing commits after it returns.
    /// Returns null when the index is ready. A build that fails or throws queues no retry, leaves the index deferred
    /// (pending-foreground) for a default-mode command, and returns why; it never throws, so the command that already
    /// did its work can still report success. When <paramref name="loadedCache"/> is given, it is used directly instead
    /// of copying and reopening the saved project while still stamping the saved file's identity.
    /// </summary>
    public static string? BuildInForeground(MotifDatabase database, IReadOnlyList<SourceListEntry>? sources = null,
        CancellationToken cancellationToken = default, LcmCache? loadedCache = null)
    {
        string? failure = null;
        try
        {
            MarkPending(database, sources);
            var outcome = (ForegroundBuildForTest.Value ?? (() => Run(database, cancellationToken, foreground: true,
                loadedCache: loadedCache)))();
            if (outcome.Status != JobStatus.Completed) failure = outcome.ResultJson ?? outcome.Status.ToString();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failure = exception.Message;
        }
        if (failure is null) return null;
        try { MarkPending(database, sources); }
        catch (Exception exception) when (exception is not OperationCanceledException) { failure += "; " + exception.Message; }
        return failure;
    }

    /// <summary>
    /// Marks every Source index generation pending without queuing a job, for a foreground-only command: the index
    /// reads as stale (pending-foreground) until a later default-mode capture or Apply refreshes it; a runner start never does.
    /// </summary>
    public static void MarkPending(MotifDatabase database, IReadOnlyList<SourceListEntry>? sources = null,
        bool deferred = true)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        MarkPendingCore(connection, transaction, sources, deferred);
        transaction.Commit();
    }

    private static void MarkPendingCore(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<SourceListEntry>? sources, bool deferred)
    {
        SourceIndexRepository.MarkAllPending(connection, transaction);
        foreach (var source in sources ?? [])
        {
            using var pending = connection.CreateCommand();
            pending.Transaction = transaction;
            pending.CommandText = "INSERT OR IGNORE INTO SourceIndexState VALUES " +
                "($source,$kind,$generation,'','{}','pending',$tokenizer,$anchor);";
            pending.Parameters.AddWithValue("$source", source.Id.ToUpperInvariant());
            pending.Parameters.AddWithValue("$kind", source.Kind.ToString());
            pending.Parameters.AddWithValue("$generation", Guid.NewGuid().ToString("N"));
            pending.Parameters.AddWithValue("$tokenizer", ParatextPassages.TokenizerVersion);
            pending.Parameters.AddWithValue("$anchor", ParatextPassages.AnchorVersion);
            pending.ExecuteNonQuery();
        }
        using (var texts = connection.CreateCommand())
        {
            texts.Transaction = transaction;
            texts.CommandText = "INSERT OR IGNORE INTO SourceIndexState VALUES " +
                "($source,$kind,$generation,'','{}','pending',$tokenizer,$anchor);";
            texts.Parameters.AddWithValue("$source", FieldWorksTextsIndex.SourceId);
            texts.Parameters.AddWithValue("$kind", FieldWorksTextsIndex.Kind);
            texts.Parameters.AddWithValue("$generation", Guid.NewGuid().ToString("N"));
            texts.Parameters.AddWithValue("$tokenizer", FieldWorksTextsIndex.TokenizerVersion);
            texts.Parameters.AddWithValue("$anchor", FieldWorksTextsIndex.AnchorVersion);
            texts.ExecuteNonQuery();
        }
        if (deferred) SourceIndexRepository.MarkAllDeferred(connection, transaction);
    }

    private static long? NextRetry(SqliteConnection connection, SqliteTransaction transaction, string projectKey)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // The running job carries the budget forward even if earlier attempts have been purged.
        command.CommandText = $"""
            SELECT 1 + COALESCE((
                SELECT MAX(CAST(json_extract({JobRepository.InputOfJobsRow}, '$.sourceIndexRetry') AS INTEGER)) FROM Jobs
                WHERE ProjectKey=$project AND Kind=$kind AND Status='running'
            ), 0) WHERE NOT EXISTS (
                SELECT 1 FROM Jobs WHERE ProjectKey=$project AND Kind=$kind AND Status='queued'
            );
            """;
        command.Parameters.AddWithValue("$project", projectKey);
        command.Parameters.AddWithValue("$kind", JobKind);
        return command.ExecuteScalar() is long retry && retry <= MaxAutomaticRequeues ? retry : null;
    }

    private static bool CanReconcile(SqliteConnection connection, string projectKey, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT NOT EXISTS (
                SELECT 1 FROM Jobs WHERE ProjectKey=$project AND Kind=$kind AND Status IN ('queued','running')
            );
            """;
        command.Parameters.AddWithValue("$project", projectKey);
        command.Parameters.AddWithValue("$kind", JobKind);
        return Equals(command.ExecuteScalar(), 1L);
    }

    private static void MarkRefreshFailed(MotifDatabase database, SourceIndexFailureReason reason)
    {
        var inputs = SourceIndexFailureInputs.Observe(database, checkProjectAccess: reason == SourceIndexFailureReason.PermanentIo);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        // Keep the observed inputs through job archival so only a fresh request can spend another retry budget.
        command.CommandText = """
            UPDATE SourceIndexState SET Status='failed', Generation=lower(hex(randomblob(16))), IdentityJson=$inputs
            WHERE SourceId=$texts AND NOT EXISTS (
                SELECT 1 FROM Jobs WHERE ProjectKey=$project AND Kind=$kind AND Status='queued'
            );
            """;
        command.Parameters.AddWithValue("$project", ProjectWorkspaceKey.Compute(database.Project));
        command.Parameters.AddWithValue("$kind", JobKind);
        command.Parameters.AddWithValue("$texts", FieldWorksTextsIndex.SourceId);
        command.Parameters.AddWithValue("$inputs", JsonSerializer.Serialize(inputs));
        command.ExecuteNonQuery();
    }

    /// <summary>Builds from the saved project, read without writing it where the Baseline holds it, and validates their identity before publication.</summary>
    public static JobOutcome Run(MotifDatabase database, CancellationToken cancellationToken = default,
        bool foreground = false, LcmCache? loadedCache = null)
    {
        try { return RunCore(database, cancellationToken, foreground, loadedCache); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException or
                                           LcmFileLockedException or LcmInitializationException or
                                           BaselineStagingException)
        {
            return Fail(database, ClassifyFailure(exception), exception.Message, cancellationToken, foreground: foreground);
        }
    }

    private static SourceIndexFailureReason ClassifyFailure(Exception exception) => exception switch
    {
        TimeoutException => SourceIndexFailureReason.Timeout,
        ProjectStartupBusyException or LcmFileLockedException => SourceIndexFailureReason.Busy,
        _ when ProjectFileHeldException.IsSharingViolation(exception) => SourceIndexFailureReason.Busy,
        _ => SourceIndexFailureReason.PermanentIo,
    };

    private static JobOutcome Fail(MotifDatabase database, SourceIndexFailureReason reason, string message,
        CancellationToken cancellationToken, bool projectWide = true, bool foreground = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var retryQueued = !foreground && (reason is SourceIndexFailureReason.Busy or SourceIndexFailureReason.Timeout) &&
            Enqueue(database, RefreshRequest.Retry);
        if (!retryQueued && projectWide) MarkRefreshFailed(database, reason);
        return new(JobStatus.Failed, JobFailureCategory.Infrastructure,
            JsonSerializer.Serialize(new { reason = reason.ToString(), message, retryQueued }));
    }

    private static JobOutcome RunCore(MotifDatabase database, CancellationToken cancellationToken, bool foreground,
        LcmCache? loadedCache)
    {
        var project = database.Project;
        var key = ProjectWorkspaceKey.Compute(project);
        ProgressSourceIdentity? projectIdentity;
        using (ProjectStartupGate.Enter(project.FullFwDataPath, cancellationToken, sourceIndex: true))
            projectIdentity = ProgressSourceIdentity.Capture(project.FullFwDataPath, ReadObserverForTest(cancellationToken));
        if (projectIdentity is null)
            return Fail(database, SourceIndexFailureReason.Busy, "The project changed while its Source index was being prepared.",
                cancellationToken, foreground: foreground);
        var inputs = SourceIndexInputs.Project(project.FullFwDataPath, projectIdentity.SidecarDigest);
        if (inputs is not null && TryKeep(database, inputs, projectIdentity, cancellationToken)) return JobOutcome.Completed;
        using var reader = loadedCache is null ? SavedProjectReader.Open(database, project, cancellationToken) : null;
        var cache = loadedCache ?? reader!.Cache;
        if ((loadedCache is null && ProgressSourceIdentity.Capture(cache.ProjectId.Path)?.Digest != projectIdentity.Digest) ||
            !projectIdentity.MatchesMetadata(project.FullFwDataPath))
            return Fail(database, SourceIndexFailureReason.Busy, "The project changed while its Source index was being prepared.",
                cancellationToken, foreground: foreground);
        var sources = SourceList.Read(cache);
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var tokeniser = SourceApprovals.Tokeniser(cache);
        var local = ScriptureLocalStore.ForInstallation().Read(key);
        var retry = false;
        (SourceIndexFailureReason Reason, string Message)? sourceFailure = null;
        foreach (var source in sources.Where(source =>
                     !string.Equals(source.Id, FieldWorksTextsIndex.SourceId, StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = local.SourcePaths.GetValueOrDefault(source.Id);
            // Read before the build: a folder that changes meanwhile then differs from its digest next time.
            var digest = SourceIndexInputs.Source(inputs, folder);
            SourceFileStamp[]? before = null;
            try
            {
                before = folder is null ? null : MetadataIfPresent(folder);
                if (source.Kind != SourceKind.Paratext || source.Error is not null || source.Status == SourceStatus.Removed ||
                    folder is null || before is null)
                    retry |= !PublishUnavailable(database, source, folder, ws, projectIdentity, source.Error, before ?? [],
                        inputDigest: digest);
                else
                    retry |= !Build(database, source, folder, ws, projectIdentity, tokeniser, cancellationToken, cache,
                        digest);
            }
            catch (Exception exception) when (SourceIoFailure(exception) is { } io)
            {
                var reason = ClassifyFailure(io);
                if (sourceFailure is null || reason == SourceIndexFailureReason.PermanentIo)
                    sourceFailure = (reason, $"{source.Id}: {exception.Message}");
                retry |= !PublishUnavailable(database, source, folder, ws, projectIdentity, exception.Message, null,
                    SourceIndexIdentity.ObserveFolder(folder));
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or System.Xml.XmlException)
            {
                retry |= !PublishUnavailable(database, source, folder, ws, projectIdentity, exception.Message, before,
                    inputDigest: digest);
            }
        }
        // A refresh is skipped only while the Texts hold a digest, so they take one only when every Source published.
        var textsDigest = retry || sourceFailure is not null ? null : SourceIndexInputs.Source(inputs, null);
        retry |= !BuildTexts(database, cache, ws, projectIdentity, textsDigest, cancellationToken);
        if (sourceFailure is { } failure)
            return Fail(database, failure.Reason, failure.Message, cancellationToken, projectWide: false, foreground: foreground);
        if (retry)
            return Fail(database, SourceIndexFailureReason.Busy, "Source inputs changed during indexing.", cancellationToken, foreground: foreground);
        return JobOutcome.Completed;
    }

    private sealed record StoredState(string Id, string Kind, string Generation, string SourceDigest, string IdentityJson,
        string Tokenizer, string Anchor);

    private static List<StoredState> ReadStates(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT SourceId, Kind, Generation, SourceDigest, IdentityJson, TokenizerVersion, AnchorVersion FROM SourceIndexState;";
        using var rows = command.ExecuteReader();
        var states = new List<StoredState>();
        while (rows.Read())
            states.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                rows.GetString(5), rows.GetString(6)));
        return states;
    }

    private static void WriteState(SqliteConnection connection, SqliteTransaction transaction, string id,
        SourceIndexIdentity identity, string status)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE SourceIndexState SET IdentityJson=$identity, Status=$status WHERE SourceId=$source;";
        command.Parameters.AddWithValue("$identity", identity.Serialize());
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$source", id);
        command.ExecuteNonQuery();
    }

    // Restamps every generation that records the inputs there now; any doubt returns false and rebuilds.
    private static bool TryKeep(MotifDatabase database, string inputs, ProgressSourceIdentity projectIdentity,
        CancellationToken cancellationToken)
    {
        var workspace = ProjectWorkspaceKey.Compute(database.Project);
        // Folders are read and hashed before the write transaction, which other writers wait on.
        var observed = new Dictionary<string, (string? Folder, SourceFileStamp[] Files, string? Digest)>(StringComparer.Ordinal);
        List<StoredState> found;
        using (var reader = database.OpenConnection()) found = ReadStates(reader, null);
        foreach (var state in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = SourceProviders.Versions(state.Kind).Folder(workspace, state.Id);
            // Stamped before the content is read, so a change in between leaves the generation stale.
            if (!TryStamp(folder, out var files)) return false;
            observed[state.Id] = (folder, files, SourceIndexInputs.Source(inputs, folder, cancellationToken));
        }
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var states = ReadStates(connection, transaction);
        if (!states.Any(state => state.Id == FieldWorksTextsIndex.SourceId)) return false;
        foreach (var state in states)
        {
            var identity = SourceIndexIdentity.Parse(state.IdentityJson);
            var provider = SourceProviders.Versions(state.Kind);
            if (identity is not { InputDigest: { } recorded, UnavailableInputs: null } ||
                state.Tokenizer != provider.TokenizerVersion || state.Anchor != provider.AnchorVersion) return false;
            if (!observed.TryGetValue(state.Id, out var seen) || seen.Digest != recorded ||
                provider.Folder(workspace, state.Id) != seen.Folder || !TryStamp(seen.Folder, out var files) ||
                !files.SequenceEqual(seen.Files)) return false;
            // A generation with no content digest is one that could not be built, which stays stale.
            WriteState(connection, transaction, state.Id,
                identity with { ProjectIdentityJson = projectIdentity.Serialize(), Files = files },
                state.SourceDigest.Length == 0 ? "stale" : "ready");
        }
        if (!projectIdentity.MatchesMetadata(database.Project.FullFwDataPath)) return false;
        transaction.Commit();
        return true;
    }

    private static bool TryStamp(string? folder, out SourceFileStamp[] files)
    {
        try
        {
            files = folder is null ? [] : MetadataIfPresent(MachineScope.FullPath(folder)) ?? [];
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            files = [];
            return false;
        }
    }

    private static SourceFileStamp[]? MetadataIfPresent(string folder)
    {
        try { return SourceIndexIdentity.Metadata(folder); }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static Exception? SourceIoFailure(Exception exception)
    {
        if (exception is InvalidDataException { InnerException: { } cause }) exception = cause;
        return exception is IOException or UnauthorizedAccessException or TimeoutException ? exception : null;
    }

    // Keeps the source handle open until the CLI regression has started its LibLCM reopen.
    private static Action? ReadObserverForTest(CancellationToken cancellationToken)
    {
        var marker = TestPoints.SourceIndexReadMarker.Value;
        return string.IsNullOrEmpty(marker) ? null : () =>
        {
            using var watcher = new FileSystemWatcher(Path.GetDirectoryName(marker)!, Path.GetFileName(marker) + ".release");
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.Created += (_, _) => release.TrySetResult();
            watcher.EnableRaisingEvents = true;
            File.WriteAllText(marker, "");
            if (!File.Exists(marker + ".release"))
                release.Task.WaitAsync(TimeSpan.FromMinutes(5), cancellationToken).GetAwaiter().GetResult();
        };
    }

    private static bool BuildTexts(MotifDatabase database, LcmCache cache, string writingSystem,
        ProgressSourceIdentity projectIdentity, string? inputDigest, CancellationToken cancellationToken)
    {
        try
        {
            return FieldWorksTextsIndex.Build(database, cache, writingSystem, projectIdentity, cancellationToken,
                inputDigest);
        }
        catch (InvalidDataException exception)
        {
            return PublishUnavailable(database, FieldWorksTextsIndex.SourceId, FieldWorksTextsIndex.Kind, "", "", "Active",
                null, writingSystem, projectIdentity, exception.Message, null, inputDigest: inputDigest);
        }
    }

    private static bool PublishUnavailable(MotifDatabase database, SourceListEntry source, string? folder,
        string writingSystem, ProgressSourceIdentity projectIdentity, string? error, SourceFileStamp[]? before,
        SourceFolderInputs? unavailableInputs = null, string? inputDigest = null) =>
        PublishUnavailable(database, source.Id, source.Kind.ToString(), source.ContextText, source.VersificationName,
            source.Status.ToString(), folder, writingSystem, projectIdentity, error, before, unavailableInputs,
            inputDigest);

    private static bool PublishUnavailable(MotifDatabase database, string sourceId, string kind, string contextText,
        string versification, string status, string? folder, string writingSystem, ProgressSourceIdentity projectIdentity,
        string? error, SourceFileStamp[]? before, SourceFolderInputs? unavailableInputs = null,
        string? inputDigest = null)
    {
        var repository = new SourceIndexRepository(database);
        var previous = repository.ReadState(sourceId);
        var files = before ?? [];
        var identity = new SourceIndexIdentity(folder is null ? "" : MachineScope.FullPath(folder), contextText,
            versification, status, writingSystem, projectIdentity.Serialize(), files, error)
            { UnavailableInputs = unavailableInputs, InputDigest = inputDigest };
        var currentFolder = SourceProviders.Versions(kind).Folder(ProjectWorkspaceKey.Compute(database.Project), sourceId);
        if (!projectIdentity.MatchesMetadata(database.Project.FullFwDataPath) ||
            (currentFolder is null ? "" : MachineScope.FullPath(currentFolder)) != identity.Folder) return false;
        if (before is not null && !identity.FolderCurrent(currentFolder)) return false;
        var versions = SourceProviders.Versions(kind);
        return repository.Publish(new(sourceId, kind, Guid.NewGuid().ToString("N"), "",
                identity.Serialize(), "stale", versions.TokenizerVersion, versions.AnchorVersion),
            [], [], [], previous?.Generation ?? "");
    }

    /// <summary>Whether a rebuild would find nothing: every generation is built and still matches its inputs.</summary>
    public static bool IsCurrent(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SourceId, Kind, IdentityJson, TokenizerVersion, AnchorVersion, Status FROM SourceIndexState;";
        using var rows = command.ExecuteReader();
        var any = false;
        while (rows.Read())
        {
            var status = rows.GetString(5);
            if (status is "failed" or SourceIndexRepository.DeferredStatus || !StateCurrent(database, rows.GetString(0),
                    rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4), status)) return false;
            any = true;
        }
        return any;
    }

    private static bool StateCurrent(MotifDatabase database, string id, string kind, string identityJson,
        string tokenizer, string anchor, string status)
    {
        var identity = SourceIndexIdentity.Parse(identityJson);
        var provider = SourceProviders.Versions(kind);
        try
        {
            var folder = provider.Folder(ProjectWorkspaceKey.Compute(database.Project), id);
            var projectPath = database.Project.FullFwDataPath;
            var current = identity?.UnavailableInputs is { } unavailable
                ? identity.ProjectCurrent(projectPath) && unavailable.Matches(SourceIndexIdentity.ObserveFolder(folder))
                : identity?.Current(projectPath, folder) == true;
            return status != "pending" && current &&
                tokenizer == provider.TokenizerVersion && anchor == provider.AnchorVersion;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Queues changed inputs from worker maintenance; reads neither build nor call this method.</summary>
    public static bool Reconcile(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        var workspace = ProjectWorkspaceKey.Compute(database.Project);
        if (!CanReconcile(connection, workspace)) return false;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SourceId, Kind, IdentityJson, TokenizerVersion, AnchorVersion, Status FROM SourceIndexState;";
        var states = new List<(string Id, string Kind, string Identity, string Tokenizer, string Anchor, string Status)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) states.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetString(5)));
        // No index state yet but a Baseline: an upgrade kept it and dropped the Source index, so queue it.
        if (states.Count == 0)
        {
            using var baselines = connection.CreateCommand();
            baselines.CommandText = "SELECT EXISTS (SELECT 1 FROM Baselines WHERE ProjectKey=$project);";
            baselines.Parameters.AddWithValue("$project", workspace);
            return Equals(baselines.ExecuteScalar(), 1L) && Enqueue(database, RefreshRequest.Reconcile);
        }
        // A foreground-only command left the index deferred: only a later default-mode command may queue its refresh.
        if (states.Any(state => state.Status == SourceIndexRepository.DeferredStatus)) return false;
        var failedRefresh = states.FirstOrDefault(state => state.Id == FieldWorksTextsIndex.SourceId && state.Status == "failed");
        if (failedRefresh.Identity is { } failedInputs)
            return !SourceIndexFailureInputs.StillCurrent(failedInputs, database) && Enqueue(database, RefreshRequest.Reconcile);
        foreach (var state in states)
        {
            if (StateCurrent(database, state.Id, state.Kind, state.Identity, state.Tokenizer, state.Anchor, state.Status))
                continue;
            return Enqueue(database, RefreshRequest.Reconcile);
        }
        return false;
    }

    internal static bool Build(MotifDatabase database, SourceListEntry source, string folder, string writingSystem,
        ProgressSourceIdentity projectIdentity, IWordTokeniser tokeniser, CancellationToken cancellationToken = default, LcmCache? cache = null,
        string? inputDigest = null)
    {
        folder = MachineScope.FullPath(folder);
        var repository = new SourceIndexRepository(database);
        var previous = repository.ReadState(source.Id);
        var files = SourceIndexIdentity.Metadata(folder);
        var identity = new SourceIndexIdentity(folder, source.ContextText, source.VersificationName,
            source.Status.ToString(), writingSystem, projectIdentity.Serialize(), files) { InputDigest = inputDigest };
        var oldIdentity = previous is null ? null : SourceIndexIdentity.Parse(previous.IdentityJson);
        var reuse = previous?.TokenizerVersion == ParatextPassages.TokenizerVersion &&
            previous.AnchorVersion == ParatextPassages.AnchorVersion && oldIdentity?.WritingSystem == writingSystem &&
            ProgressSourceIdentity.Parse(oldIdentity.ProjectIdentityJson)?.SidecarDigest == projectIdentity.SidecarDigest;
        var read = ParatextPassages.ReadReport(folder, cancellationToken);
        var chapters = read.Passages;
        var passages = new List<SourcePassage>();
        var wordforms = new Dictionary<string, SourceWordform>(StringComparer.Ordinal);
        var places = new List<SourceWordPlace>();
        foreach (var chapter in chapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var old = reuse ? repository.ReadPassage(source.Id, chapter.Locator) : null;
            var start = places.Count;
            if (old?.ContentHash == chapter.Hash)
            {
                var after = 0;
                while (true)
                {
                    var page = repository.ReadPage(source.Id, chapter.Locator, after, 200);
                    if (page.Count == 0) break;
                    foreach (var row in page)
                    {
                        places.Add(row.Place);
                        // Spelled as this generation first meets it, which the previous one need not have done.
                        wordforms.TryAdd(row.Wordform.WordformKey, row.Wordform with { Display = row.Place.Surface });
                    }
                    after = page[^1].Place.Ordinal;
                }
            }
            else
            {
                PassageTokenized.Value?.Invoke(chapter.Locator);
                var ordinal = 0;
                foreach (var word in ParatextPassages.Tokenize(chapter, tokeniser))
                {
                    var normalized = word.Surface.Normalize(NormalizationForm.FormC).ToLowerInvariant();
                    var wordKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(writingSystem + "\0" + normalized)));
                    wordforms.TryAdd(wordKey, new(wordKey, writingSystem, normalized, word.Surface));
                    places.Add(new(chapter.Locator, ++ordinal, word.Anchor, word.Verse, word.Surface, wordKey));
                }
            }
            var count = places.Count - start;
            passages.Add(new(chapter.Locator, chapter.Locator, chapter.Hash, count,
                places.Skip(start).Count(place => place.Surface.EnumerateRunes().Any(Rune.IsLetter))));
        }
        (places, var unreadable, var orphaned, var conflicts) = OverlayApprovals(cache, source.Id, chapters, places);
        identity = identity with { UnreadableApprovals = unreadable, OrphanedApprovals = orphaned, ConflictedApprovals = conflicts,
            UnplacedText = [.. new SegmentTexts([], read.Unplaced).Groups()] };
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', passages.Select(p => p.PassageId + ":" + p.ContentHash)))));
        var state = new SourceIndexState(source.Id, source.Kind.ToString(), Guid.NewGuid().ToString("N"), digest,
            identity.Serialize(), "ready", ParatextPassages.TokenizerVersion, ParatextPassages.AnchorVersion);
        using var stage = SourceIndexStage.Create(state, passages, wordforms.Values, places);
        cancellationToken.ThrowIfCancellationRequested();
        var currentFolder = ScriptureLocalStore.ForInstallation().Read(ProjectWorkspaceKey.Compute(database.Project))
            .SourcePaths.GetValueOrDefault(source.Id);
        if (!projectIdentity.MatchesMetadata(database.Project.FullFwDataPath) || !identity.FolderCurrent(currentFolder))
            return false;
        return repository.Publish(stage, previous?.Generation ?? "");
    }

    // Marks approved and stale places; unreadable and orphaned approvals are returned, never dropped.
    private static (List<SourceWordPlace> Places, string[] Unreadable, string[] Orphaned,
        SIL.Motif.Contract.Responses.SourceApprovalConflict[] Conflicts) OverlayApprovals(
        LcmCache? cache, string sourceId, IReadOnlyList<ParatextPassage> chapters, List<SourceWordPlace> places)
    {
        var marked = new Dictionary<string, OccurrenceApproval>(StringComparer.Ordinal);
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = Array.Empty<string>();
        var orphaned = new SortedSet<string>(StringComparer.Ordinal);
        var conflicts = new List<SIL.Motif.Contract.Responses.SourceApprovalConflict>();
        if (cache is not null)
        {
            var set = SourceApprovals.ReadReporting(cache, sourceId);
            unreadable = [.. set.Unreadable];
            var byLocator = chapters.ToDictionary(chapter => chapter.Locator, StringComparer.Ordinal);
            foreach (var (locator, document) in set.Documents)
                if (byLocator.TryGetValue(locator, out var chapter))
                    foreach (var approval in SourceApprovals.Evaluate(cache, document, chapter)) marked[approval.Anchor] = approval;
                else if (document.Approvals.Count > 0) orphaned.Add(locator);
            foreach (var (anchor, analyses) in set.Conflicts)
            {
                conflicts.Add(new(anchor, analyses.Select(guid => guid.ToString("D")).ToArray()));
                if (byLocator.ContainsKey(ScriptureApprovalDocument.PassageOf(anchor))) conflicted.Add(anchor);
                else orphaned.Add(ScriptureApprovalDocument.PassageOf(anchor));
            }
        }
        return (places.Select(place => marked.TryGetValue(place.Anchor, out var approval)
            ? place with
            {
                ReadingKey = approval.Analysis.ToString("D"),
                State = approval.State == ApprovalState.Approved ? "approved" : "stale",
            }
            : conflicted.Contains(place.Anchor)
                ? place with { ReadingKey = null, Signature = null, State = "conflict" }
                : place with { ReadingKey = null, Signature = null, State = "unmeasured" }).ToList(),
            unreadable, [.. orphaned], [.. conflicts]);
    }
}
