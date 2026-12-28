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

    /// <summary>Maximum number of Applies whose bound before-runs are retained per Baseline semantic identity.</summary>
    internal const int MaxExemptAppliesPerBaseline = 1;

    /// <summary>Maximum number of non-Trial-held binding rows retained across all Baselines.</summary>
    internal const int MaxRetainedBindings = 10;

    // One Apply's runs are a unit kept or dropped whole, so the row limit never splits them; Trial-cited rows stay.
    private static readonly string PrunableSql =
        "WITH UnitRows AS (" +
        "SELECT b.Id, b.SemanticIdentityJson, a.ProposalId IS NOT NULL AS FromApply, " +
        "CASE WHEN a.ProposalId IS NULL THEN 'run:' || COALESCE(a.InvocationId, b.AssessmentId) " +
        "ELSE 'apply:' || a.ProposalId END AS Unit " +
        "FROM BeforeAssessmentBinding b " +
        "JOIN Assessments a ON a.AssessmentId = b.AssessmentId), " +
        "Units AS (" +
        "SELECT SemanticIdentityJson, Unit, FromApply, MAX(Id) AS LatestId, COUNT(*) AS Size FROM UnitRows " +
        "GROUP BY SemanticIdentityJson, Unit, FromApply), " +
        "RankedUnits AS (" +
        "SELECT SemanticIdentityJson, Unit, FromApply, LatestId, Size, " +
        "ROW_NUMBER() OVER (PARTITION BY SemanticIdentityJson, FromApply ORDER BY LatestId DESC) AS BaselineRank " +
        "FROM Units), " +
        "Eligible AS (" +
        "SELECT SemanticIdentityJson, Unit, " +
        "ROW_NUMBER() OVER (ORDER BY LatestId DESC) AS Position, " +
        "SUM(Size) OVER (ORDER BY LatestId DESC ROWS UNBOUNDED PRECEDING) AS RowsThroughUnit " +
        $"FROM RankedUnits WHERE FromApply = 0 OR BaselineRank <= {MaxExemptAppliesPerBaseline}) " +
        "SELECT Id FROM BeforeAssessmentBinding WHERE Id NOT IN " +
        "(SELECT r.Id FROM UnitRows r JOIN Eligible e " +
        "ON e.SemanticIdentityJson = r.SemanticIdentityJson AND e.Unit = r.Unit " +
        $"WHERE e.Position = 1 OR e.RowsThroughUnit <= {MaxRetainedBindings}) AND NOT EXISTS " +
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

    /// <summary>Returns every bound Assessment of one kind for a semantic project state, newest measurement first.</summary>
    public IReadOnlyList<string> FindAll(BaselineSemanticIdentity identity, string kind)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT b.AssessmentId FROM BeforeAssessmentBinding b " +
            "JOIN Assessments a ON a.AssessmentId = b.AssessmentId " +
            "WHERE b.SemanticIdentityJson = $identity AND a.Kind = $kind ORDER BY a.SavedUtc DESC, b.Id DESC;";
        command.Parameters.AddWithValue("$identity", JsonSerializer.Serialize(identity));
        command.Parameters.AddWithValue("$kind", kind);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return [.. ids.Distinct(StringComparer.Ordinal)];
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
