using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The rows of <c>ProgressEvents</c>. No clean-up deletes them and a store upgrade carries them; they name a Proposal
/// but hold no key to it, so they outlive a deleted Draft.
/// </summary>
public static class ProgressEventStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Lets a test make the write fail; tests set it, nothing else does.
    internal static readonly AsyncLocal<Action?> FaultForTest = new();

    /// <summary>
    /// Writes one event inside the caller's transaction. A failure rolls back to before the row and is reported to
    /// <paramref name="failed"/>, so recording never fails the change it records.
    /// </summary>
    public static void TryAppend(SqliteConnection connection, SqliteTransaction transaction, ProgressEvent facts,
        DateTimeOffset now, Action<Exception>? failed = null)
    {
        const string savepoint = "progressEvent";
        try
        {
            transaction.Save(savepoint);
            try
            {
                Append(connection, transaction, facts, now);
                transaction.Release(savepoint);
            }
            catch
            {
                transaction.Rollback(savepoint);
                throw;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failed?.Invoke(exception);
        }
    }

    /// <summary>Writes one event in a transaction of its own; a failure is reported and swallowed.</summary>
    public static void TryAppend(Func<SqliteConnection> open, ProgressEvent facts, DateTimeOffset now,
        Action<Exception>? failed = null)
    {
        try
        {
            using var connection = open();
            using var transaction = connection.BeginTransaction(deferred: false);
            TryAppend(connection, transaction, facts, now, failed);
            transaction.Commit();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failed?.Invoke(exception);
        }
    }

    private static void Append(SqliteConnection connection, SqliteTransaction transaction, ProgressEvent facts,
        DateTimeOffset now)
    {
        FaultForTest.Value?.Invoke();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", facts.ProposalId);
        command.CommandText = "SELECT COALESCE((SELECT ProposalNumber FROM ProgressEvents WHERE ProposalId = $id LIMIT 1), " +
            "(SELECT COALESCE(MAX(ProposalNumber), 0) + 1 FROM ProgressEvents));";
        var number = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        var backtrackOf = facts.BacktrackOf;
        if (backtrackOf is null && facts.Outcome == ProposalLifecycle.ToWire(ProposalStatus.Applied))
        {
            command.CommandText = "SELECT COALESCE((SELECT ProposalId FROM Proposals WHERE SupersededBy = $id LIMIT 1), " +
                "(SELECT ProposalId FROM ProgressEvents WHERE ProposalId = $id AND Outcome = 'reverted' LIMIT 1));";
            backtrackOf = command.ExecuteScalar() as string;
        }
        var ts = Timestamp(now);
        var row = facts with { ProposalNumber = number, Ts = ts, BacktrackOf = backtrackOf };
        command.CommandText = "INSERT INTO ProgressEvents (ProposalNumber, ProposalId, Outcome, RecordedUtc, EventJson) " +
            "VALUES ($number, $id, $outcome, $ts, $json);";
        command.Parameters.AddWithValue("$number", number);
        command.Parameters.AddWithValue("$outcome", row.Outcome);
        command.Parameters.AddWithValue("$ts", ts);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(row, Options));
        command.ExecuteNonQuery();
        if (row is { CoverageState: { } key, CoverageStatePayload: { } payload })
            CoverageStateStore.Write(connection, transaction, key, payload);
    }

    /// <summary>
    /// The events oldest first: those recorded from <paramref name="from"/> on, or from the first event of
    /// <paramref name="proposalId"/> on, which is none when no event names it.
    /// </summary>
    public static IReadOnlyList<ProgressEvent> Read(SqliteConnection connection, DateTimeOffset? from, string? proposalId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EventJson FROM ProgressEvents WHERE " + (from is null
            ? "EventId >= (SELECT MIN(EventId) FROM ProgressEvents WHERE ProposalId = $from)"
            : "RecordedUtc >= $from") + " ORDER BY EventId;";
        command.Parameters.AddWithValue("$from", from is { } time ? Timestamp(time) : proposalId);
        using var reader = command.ExecuteReader();
        var events = new List<ProgressEvent>();
        while (reader.Read())
            events.Add(NamingAbsent(JsonSerializer.Deserialize<ProgressEvent>(reader.GetString(0), Options)!));
        return events;
    }

    // A row from before these counts were recorded names none of them as missing.
    private static ProgressEvent NamingAbsent(ProgressEvent row)
    {
        var named = row.Unavailable ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (row.Inventory is not null || named.Values.Any(fields => fields.Contains("inventory"))) return row;
        var unavailable = named.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        unavailable[ProgressUnavailable.NotRecorded] = row.Delta is null ? ["inventory"] : ["inventory", "delta.adHocRules"];
        return row with { Unavailable = unavailable };
    }

    private static string Timestamp(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>The Proposal's recorded Apply that still stands: null when none, or when an undo came after it.</summary>
    public static ProgressEvent? LastApplied(SqliteConnection connection, SqliteTransaction transaction, string proposalId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EventJson FROM ProgressEvents WHERE ProposalId = $id " +
            "AND Outcome IN ('applied', 'reverted') ORDER BY EventId DESC LIMIT 1;";
        command.Parameters.AddWithValue("$id", proposalId);
        var newest = command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<ProgressEvent>(json, Options) : null;
        return newest?.Outcome == ProposalLifecycle.ToWire(ProposalStatus.Applied) ? newest : null;
    }

    /// <summary>For each Proposal id whose latest Apply or undo event is an Apply, that Apply event.</summary>
    public static IReadOnlyDictionary<string, ProgressEvent> LastApplied(
        SqliteConnection connection, IEnumerable<string> proposalIds)
    {
        var result = new Dictionary<string, ProgressEvent>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Outcome, EventJson FROM ProgressEvents WHERE ProposalId = $id " +
            "AND Outcome IN ('applied', 'reverted') ORDER BY EventId DESC LIMIT 1;";
        var idParameter = command.Parameters.Add("$id", SqliteType.Text);
        var applied = ProposalLifecycle.ToWire(ProposalStatus.Applied);
        foreach (var id in proposalIds)
        {
            idParameter.Value = id;
            using var reader = command.ExecuteReader();
            if (reader.Read() && reader.GetString(0) == applied)
                result[id] = JsonSerializer.Deserialize<ProgressEvent>(reader.GetString(1), Options)!;
        }
        return result;
    }
}
