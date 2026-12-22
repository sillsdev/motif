using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>
/// The SQLite connection settings and failure classification shared by every database Motif owns.
/// </summary>
/// <remarks>
/// A schema module owns its DDL, generation number, migration ladder and <c>ValidateSchema</c>; none of
/// that belongs here. What belongs here is what is true of a SQLite connection regardless of which schema
/// it happens to hold — WAL, the busy timeout, and which storage engine error codes mean the file itself
/// is unreadable. <see cref="MotifSchema"/> and <see cref="MachineSchema"/> both configure their
/// connections through this module so the two databases cannot drift on any of it.
/// </remarks>
public static class SqliteConnections
{
    /// <summary>The connection busy timeout used for short-lived worker database sessions.</summary>
    public const int BusyTimeoutMilliseconds = 15000;

    /// <summary>The short SQLite busy timeout used by test probes and cancellation-bounded waits.</summary>
    internal const int ShortBusyTimeoutMilliseconds = 100;

    /// <summary>The non-waiting SQLite busy timeout used by probes that should fail immediately when another connection holds a lock.</summary>
    internal const int NoWaitBusyTimeoutMilliseconds = 0;

    internal static void SetBusyTimeout(SqliteConnection connection, int milliseconds)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = " + milliseconds + ";";
        command.ExecuteNonQuery();
    }

    /// <summary>Sets a temporary <c>busy_timeout</c> on <paramref name="connection"/> and restores the prior setting on dispose.</summary>
    internal static IDisposable TemporaryBusyTimeout(SqliteConnection connection, int milliseconds)
    {
        using var read = connection.CreateCommand();
        read.CommandText = "PRAGMA busy_timeout;";
        var previous = Convert.ToInt32(read.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        SetBusyTimeout(connection, milliseconds);
        return new RestoreBusyTimeout(connection, previous);
    }

    private sealed class RestoreBusyTimeout(SqliteConnection connection, int previous) : IDisposable
    {
        public void Dispose() => SetBusyTimeout(connection, previous);
    }

    internal static void ConfigureConnection(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "PRAGMA busy_timeout = " + BusyTimeoutMilliseconds + "; PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON;";
        command.ExecuteNonQuery();
    }

    internal static void ConfigureSession(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = " + BusyTimeoutMilliseconds + "; PRAGMA foreign_keys = ON;";
        command.ExecuteNonQuery();
    }

    internal static void EnableWal(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is SQLite reporting another connection's lock (BUSY or LOCKED) after the
    /// busy timeout ran out, or a lost race for a WAL lock (PROTOCOL), which a step that has saved nothing may refuse
    /// as retryable.
    /// </summary>
    public static bool IsBusy(Exception exception) =>
        exception is SqliteException sqlite && IsBusyCode(sqlite.SqliteErrorCode);

    private static bool IsBusyCode(int errorCode) => errorCode is 5 or 6 or 15;

    /// <summary>
    /// Whether <paramref name="exception"/> or anything it wraps is a SQLite BUSY, LOCKED or PROTOCOL, so a caller that
    /// saved nothing can refuse as retryable instead of reporting damage.
    /// </summary>
    public static bool IsBusyInChain(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (IsBusy(current)) return true;
        return false;
    }

    internal static bool IsCorruption(SqliteException exception) => IsCorruptionCode(exception.SqliteErrorCode);

    internal static bool IsCorruptionCode(int errorCode) => errorCode is 11 or 26;

    /// <summary>
    /// Whether the SQLite error code is one of PERM, BUSY, LOCKED, READONLY, IOERR, FULL, CANTOPEN or PROTOCOL.
    /// </summary>
    internal static bool IsStorageUnavailableCode(int errorCode) => IsBusyCode(errorCode) || errorCode is 3 or 8 or 10 or 13 or 14;
}
