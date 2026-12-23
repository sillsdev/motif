using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Store;

/// <summary>What an exception nobody planned for may say about the store.</summary>
public static class UnexpectedFailure
{
    /// <summary>
    /// <see cref="FailureReason.StoreInconsistent"/> only when a check of the store found the damage: SQLite reports
    /// corruption, or an integrity check threw <see cref="InvalidDataException"/>. Anything else is <see cref="FailureReason.InternalError"/>.
    /// </summary>
    public static FailureReason ReasonFor(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is InvalidDataException || current is SqliteException sqlite && SqliteConnections.IsCorruption(sqlite))
                return FailureReason.StoreInconsistent;
        return FailureReason.InternalError;
    }

    /// <summary>
    /// The exception's own message. Stored data Motif could not read is said to be that; any other internal error says
    /// the stored data was not found to be damaged.
    /// </summary>
    public static string MessageFor(Exception exception)
    {
        var message = string.IsNullOrWhiteSpace(exception.Message) ? "An unexpected failure occurred." : exception.Message;
        if (ReasonFor(exception) == FailureReason.StoreInconsistent) return message;
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is JsonException or KeyNotFoundException)
                return $"Motif could not read the stored data for this project: {message.TrimEnd('.')}. Keep a copy " +
                    "with 'motif store backup --project <fwdata>', then report this message to the Motif developers.";
        return $"Internal error in Motif: {message.TrimEnd('.')}. The project's stored data was not found to be damaged.";
    }
}
