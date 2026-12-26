using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Store;

/// <summary>Holds bounded promoted Assessment bindings to saved semantic project states.</summary>
public sealed class BeforeAssessmentBindingRepository(MotifDatabase database)
{
    /// <summary>Records a binding without altering the immutable Assessment.</summary>
    public void Bind(string assessmentId, BaselineSemanticIdentity identity)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO BeforeAssessmentBinding (AssessmentId, SemanticIdentityJson) VALUES ($id, $identity);";
        command.Parameters.AddWithValue("$id", assessmentId);
        command.Parameters.AddWithValue("$identity", JsonSerializer.Serialize(identity));
        command.ExecuteNonQuery();
        Prune(connection, transaction);
        transaction.Commit();
    }

    /// <summary>Records bindings for several Assessments in one transaction: all of them or none.</summary>
    public void BindAll(IReadOnlyList<string> assessmentIds, BaselineSemanticIdentity identity)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var identityJson = JsonSerializer.Serialize(identity);
        foreach (var assessmentId in assessmentIds)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO BeforeAssessmentBinding (AssessmentId, SemanticIdentityJson) VALUES ($id, $identity);";
            command.Parameters.AddWithValue("$id", assessmentId);
            command.Parameters.AddWithValue("$identity", identityJson);
            command.ExecuteNonQuery();
        }
        Prune(connection, transaction);
        transaction.Commit();
    }

    internal static void Prune(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM BeforeAssessmentBinding WHERE Id IN (" + PrunableSql + ");";
        command.ExecuteNonQuery();
    }

    /// <summary>The ids of the bindings <see cref="Prune"/> would delete, read without deleting.</summary>
    internal static IReadOnlyList<long> Prunable(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = PrunableSql + ";";
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>Maximum number of Apply-bound before-runs retained per Baseline semantic identity.</summary>
    internal const int MaxExemptApplyBeforeRunsPerBaseline = 1;

    /// <summary>Maximum number of non-Trial-held binding rows retained across all Baselines.</summary>
    internal const int MaxRetainedBindings = 10;

    // Keeps carried standalone bindings, newest Apply run per Baseline (max 10 rows), and Trial-cited ones.
    private static readonly string PrunableSql =
        "WITH ApplyRuns AS (" +
        "SELECT b.SemanticIdentityJson, " +
        "COALESCE(a.InvocationId, 'assessment:' || b.AssessmentId) AS RunKey, " +
        "MAX(b.Id) AS LatestId " +
        "FROM BeforeAssessmentBinding b " +
        "JOIN Assessments a ON a.AssessmentId = b.AssessmentId " +
        "WHERE a.ProposalId IS NOT NULL " +
        "GROUP BY b.SemanticIdentityJson, RunKey), " +
        "RankedApplyRuns AS (" +
        "SELECT SemanticIdentityJson, RunKey, " +
        "ROW_NUMBER() OVER (PARTITION BY SemanticIdentityJson ORDER BY LatestId DESC) AS RunRank " +
        "FROM ApplyRuns), " +
        "KeptPerBaseline AS (" +
        "SELECT b.Id FROM BeforeAssessmentBinding b " +
        "JOIN Assessments a ON a.AssessmentId = b.AssessmentId " +
        "LEFT JOIN RankedApplyRuns r ON r.SemanticIdentityJson = b.SemanticIdentityJson " +
        "AND r.RunKey = COALESCE(a.InvocationId, 'assessment:' || b.AssessmentId) " +
        $"WHERE a.ProposalId IS NULL OR r.RunRank <= {MaxExemptApplyBeforeRunsPerBaseline}) " +
        "SELECT Id FROM BeforeAssessmentBinding WHERE Id NOT IN " +
        $"(SELECT Id FROM KeptPerBaseline ORDER BY Id DESC LIMIT {MaxRetainedBindings}) AND NOT EXISTS " +
        "(SELECT 1 FROM Jobs j, json_each(CASE WHEN json_valid(" + JobRepository.InputJsonOf("j.JobId") + ") THEN " + JobRepository.InputJsonOf("j.JobId") + " ELSE '{}' END, " +
        "'$.baselineAssessmentIds') x " +
        "JOIN Assessments held ON held.AssessmentId = x.value " +
        "JOIN Assessments bound ON bound.AssessmentId = BeforeAssessmentBinding.AssessmentId " +
        "WHERE j.Kind = 'trial' AND (held.AssessmentId = bound.AssessmentId OR " +
        "held.InvocationId = bound.InvocationId))";

    /// <summary>Returns the bound Assessment only for the exact semantic identity.</summary>
    public string? Find(BaselineSemanticIdentity identity)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT AssessmentId FROM BeforeAssessmentBinding WHERE SemanticIdentityJson = $identity ORDER BY Id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$identity", JsonSerializer.Serialize(identity));
        return command.ExecuteScalar() as string;
    }

    /// <summary>Returns the newest binding for one Assessment kind and semantic project state.</summary>
    public string? Find(BaselineSemanticIdentity identity, string kind)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT b.AssessmentId FROM BeforeAssessmentBinding b " +
            "JOIN Assessments a ON a.AssessmentId = b.AssessmentId " +
            "WHERE b.SemanticIdentityJson = $identity AND a.Kind = $kind ORDER BY b.Id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$identity", JsonSerializer.Serialize(identity));
        command.Parameters.AddWithValue("$kind", kind);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Returns the bound member of a particular invocation and Assessment kind.</summary>
    public string? Find(BaselineSemanticIdentity identity, string kind, string invocationId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT b.AssessmentId FROM BeforeAssessmentBinding b " +
            "JOIN Assessments a ON a.AssessmentId = b.AssessmentId WHERE b.SemanticIdentityJson = $identity " +
            "AND a.Kind = $kind AND a.InvocationId = $invocation ORDER BY b.Id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$identity", JsonSerializer.Serialize(identity));
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$invocation", invocationId);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Whether a before record stands for the same grammar as the Baseline: identical, same semantics or bound to it.</summary>
    public bool MatchesBaseline(AssessmentRecord before, BaselineToken after)
    {
        var first = JsonSerializer.Deserialize<BaselineToken>(before.BaselineToken, SIL.Motif.Contract.MotifJson.CreateOptions());
        return after.HasSameSemanticIdentity(first) || Contains(before.AssessmentId, after.SemanticIdentity);
    }

    /// <summary>Checks whether a specific Assessment is bound to this semantic project state.</summary>
    public bool Contains(string assessmentId, BaselineSemanticIdentity identity)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM BeforeAssessmentBinding WHERE AssessmentId = $id AND SemanticIdentityJson = $identity LIMIT 1;";
        command.Parameters.AddWithValue("$id", assessmentId);
        command.Parameters.AddWithValue("$identity", JsonSerializer.Serialize(identity));
        return command.ExecuteScalar() is not null;
    }
}
