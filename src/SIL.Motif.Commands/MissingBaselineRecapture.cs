using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands;

/// <summary>
/// Lets a verb that may write its store carry on when the project's current Baseline folder is gone, by capturing the
/// project again through the one capture path.
/// </summary>
/// <remarks>
/// A copied project's store still names the Baseline its original captured, and the original's next capture releases that
/// folder once no registered store names it. The copy's Baseline is a snapshot of its own project, so capturing again loses
/// nothing. Read verbs, and dry runs, never reach this: they refuse and name the capture command.
/// </remarks>
internal static class MissingBaselineRecapture
{
    private static readonly AsyncLocal<bool> Recapturing = new();

    /// <summary>
    /// Wraps a verb so it recaptures once, and runs again, when it met a Baseline whose folder is gone. A verb that wrote to the
    /// store before it refused is never rerun: the missing-Baseline check must come before any write.
    /// </summary>
    internal static Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> Around<T>(
        Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> act) where T : class? =>
        (database, project) =>
        {
            if (Recapturing.Value || !ReadVerbStoreAccess.RecaptureAllowed) return act(database, project);
            // Adopts rows a pre-rekey relocation left under the old path key; a busy store is the verb's to report.
            try { WorkspaceRekey.AdoptSingleOtherKey(database, ProjectWorkspaceKey.Compute(project)); }
            catch (SqliteException) { }
            using var writes = WriteWatch.Begin(database);
            var outcome = Attempt(act, database, project);
            if (!Missed(outcome) || writes.Wrote) return Unwrap(outcome);
            var (applies, refusal) = Recapture(database, project);
            if (!applies) return Unwrap(outcome);
            return refusal is null ? act(database, project) : CommandOutcome<T>.Refused(refusal);
        };

    private static CommandOutcome<T> Unwrap<T>(Attempted<T> attempted) where T : class?
    {
        if (attempted.Failure is not null) ExceptionDispatchInfo.Capture(attempted.Failure).Throw();
        return attempted.Result!;
    }

    /// <summary>Whether a refusal says a Baseline is missing, by the shape every such code shares.</summary>
    internal static bool NamesMissingBaseline(string code) =>
        // A Trial's failed Before parse shares the suffix, and running it again would parse again.
        code != RefusalCodes.TrialBaselineUnavailable && (code is RefusalCodes.BaselineMissing ||
        code.EndsWith(".no-baseline", StringComparison.Ordinal) ||
        code.EndsWith(".baseline-missing", StringComparison.Ordinal) ||
        code.EndsWith(".baseline-unavailable", StringComparison.Ordinal));

    private sealed record Attempted<T>(CommandOutcome<T>? Result, BaselineFolderMissingException? Failure) where T : class?;

    private static Attempted<T> Attempt<T>(Func<MotifDatabase, ProjectLocator, CommandOutcome<T>> act,
        MotifDatabase database, ProjectLocator project) where T : class?
    {
        try { return new Attempted<T>(act(database, project), null); }
        catch (BaselineFolderMissingException failure) { return new Attempted<T>(null, failure); }
    }

    private static bool Missed<T>(Attempted<T> attempted) where T : class? =>
        attempted.Failure is not null || attempted.Result is { Succeeded: false, Refusal: { } refusal } &&
            NamesMissingBaseline(refusal.Code);

    // Not applicable when the store names no Baseline; a null refusal means rerun.
    private static (bool Applies, Refusal? Refusal) Recapture(MotifDatabase database, ProjectLocator project)
    {
        var current = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
        if (current is null) return (false, null);
        if (File.Exists(current.FwDataPath)) return (true, null);
        Recapturing.Value = true;
        try
        {
            SIL.Motif.Commands.Queries.TryWordSessions.Evict(project.FullFwDataPath);
            var captured = BaselineCaptureCommand.CaptureWithin(database, project,
                new BaselineCaptureRequest(project.FullFwDataPath), RunnerOptions.ResolveRoot(), TimeProvider.System);
            if (!captured.Succeeded) return (true, captured.Refusal);
            InvocationOutput.Notice(NoticeKinds.Info, Describe(current.Token.BundleDigest, captured.Value!.Token.BundleDigest));
            return (true, null);
        }
        finally { Recapturing.Value = false; }
    }

    internal static string Describe(string oldDigest, string newDigest) =>
        string.Equals(oldDigest, newDigest, StringComparison.Ordinal)
            ? "This project's Baseline folder was gone, as happens to a copied project, so Motif captured the project again " +
              "from its own saved file; it is the same snapshot as before (" + Short(newDigest) + ")."
            : "This project's Baseline folder was gone, as happens to a copied project, so Motif captured the project again " +
              "from its own saved file; the project changed since its last Baseline (" + Short(oldDigest) + " to " +
              Short(newDigest) + "), so Assessments and Trials from before compare against the old one.";

    private static string Short(string digest) => digest.Length > 19 ? digest[..19] : digest;

    // Sees whether the store was committed to by anything else while a verb ran, through a connection of its own.
    private sealed class WriteWatch : IDisposable
    {
        private readonly SqliteConnection? _connection;
        private readonly long _before;

        private WriteWatch(SqliteConnection? connection, long before)
        {
            _connection = connection;
            _before = before;
        }

        internal static WriteWatch Begin(MotifDatabase database)
        {
            var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database.FullPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            connection.Open();
            return new WriteWatch(connection, Version(connection));
        }

        // True when a commit landed since the watch began.
        internal bool Wrote => _connection is not null && Version(_connection) != _before;

        public void Dispose() => _connection?.Dispose();

        private static long Version(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA data_version;";
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
