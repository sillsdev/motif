using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// What a retention walk would remove, recorded step by step without writing to the store. Each step that would delete
/// rows hides them behind temp views of the same table names, so the later steps and the per-user sweep read the store
/// as it would be after the earlier ones, the way a real walk sees it. The plan must be disposed before it is replayed,
/// because the views shadow the tables the replay deletes from.
/// </summary>
internal sealed class RetentionPlan : IDisposable
{
    private const string Gone = "temp.PlanGone";
    private const string AssessmentKind = "a", InvocationKind = "i", BindingKind = "b", JobKind = "j",
        ReviewReportKind = "rr", ReportKind = "r";

    // Each shadowed table with the rule that hides its removed rows.
    private static readonly (string Table, string Hidden)[] Views =
    [
        ("Assessments", $"AssessmentId IN (SELECT Id FROM {Gone} WHERE Kind = 'a')"),
        ("RetainedInvocationMembers", $"AssessmentId IN (SELECT Id FROM {Gone} WHERE Kind = 'a')"),
        ("RetainedInvocations", $"InvocationId IN (SELECT Id FROM {Gone} WHERE Kind = 'i')"),
        ("BeforeAssessmentBinding", $"CAST(Id AS TEXT) IN (SELECT Id FROM {Gone} WHERE Kind = 'b')"),
        ("Jobs", $"JobId IN (SELECT Id FROM {Gone} WHERE Kind = 'j')"),
        ("JobPayloads", $"JobId IN (SELECT Id FROM {Gone} WHERE Kind = 'j')"),
        ("ReviewReports", $"ReportId IN (SELECT Id FROM {Gone} WHERE Kind = 'rr')"),
        ("Reports", $"ReportId IN (SELECT Id FROM {Gone} WHERE Kind = 'r')"),
        // A removal that deletes Assessments also drops every run no Assessment or retained run still names.
        ("AssessmentInvocations", $"""
            EXISTS (SELECT 1 FROM {Gone} WHERE Kind = 'a')
            AND NOT EXISTS (SELECT 1 FROM main.Assessments a WHERE a.InvocationId = main.AssessmentInvocations.InvocationId
                AND a.AssessmentId NOT IN (SELECT Id FROM {Gone} WHERE Kind = 'a'))
            AND NOT EXISTS (SELECT 1 FROM main.RetainedInvocations r WHERE r.ArtifactInvocationId = main.AssessmentInvocations.InvocationId
                AND r.InvocationId NOT IN (SELECT Id FROM {Gone} WHERE Kind = 'i'))
            """),
    ];

    private abstract record Step;

    private sealed record AssessmentsStep(string Phase, IReadOnlyList<string> Ids,
        IReadOnlyList<(string Artifact, string[] Requires)> Artifacts) : Step;

    private sealed record BindingsStep(IReadOnlyList<long> Ids) : Step;

    private sealed record JobsStep(IReadOnlyList<string> JobIds, IReadOnlyList<string> ReviewReportIds,
        IReadOnlyList<string> ReportIds) : Step;

    private sealed record DifferencesStep(IReadOnlyList<string> ProposalIds) : Step;

    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction? _transaction;
    private readonly List<Step> _steps = [];
    private IReadOnlyList<string> _files = [];
    private bool _shadowing;

    /// <summary>Starts an empty plan whose views read through <paramref name="connection"/>.</summary>
    internal RetentionPlan(SqliteConnection connection, SqliteTransaction? transaction)
    {
        _connection = connection;
        _transaction = transaction;
        DropViews();
        Run($"CREATE TEMP TABLE IF NOT EXISTS PlanGone (Kind TEXT NOT NULL, Id TEXT NOT NULL, PRIMARY KEY (Kind, Id)) WITHOUT ROWID;");
        Run($"DELETE FROM {Gone};");
        foreach (var (table, hidden) in Views)
            Run($"CREATE TEMP VIEW {table} AS SELECT * FROM main.{table} WHERE NOT ({hidden});");
        _shadowing = true;
    }

    /// <summary>A short digest of everything the plan removes, so an Apply can tell the store moved since the plan.</summary>
    internal string Id
    {
        get
        {
            var text = new StringBuilder();
            foreach (var step in _steps)
                switch (step)
                {
                    case AssessmentsStep assessments:
                        text.Append("a:").Append(assessments.Phase).Append(':').AppendJoin(',', assessments.Ids).Append('\n');
                        break;
                    case BindingsStep bindings:
                        text.Append("b:").AppendJoin(',', bindings.Ids.Select(id => id.ToString(CultureInfo.InvariantCulture))).Append('\n');
                        break;
                    case JobsStep jobs:
                        text.Append("j:").AppendJoin(',', jobs.JobIds).Append(";rr:").AppendJoin(',', jobs.ReviewReportIds)
                            .Append(";r:").AppendJoin(',', jobs.ReportIds).Append('\n');
                        break;
                    case DifferencesStep differences:
                        text.Append("d:").AppendJoin(',', differences.ProposalIds).Append('\n');
                        break;
                }
            text.Append("f:").AppendJoin('\n', _files);
            return "plan-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
        }
    }

    /// <summary>Records the Assessments a phase would remove, and the run artifacts that go once all that need them do.</summary>
    internal void RecordAssessments(string phase, IReadOnlyCollection<string> ids,
        IReadOnlyList<(string Artifact, string[] Requires)> artifacts)
    {
        var sorted = ids.Order(StringComparer.Ordinal).ToArray();
        MarkGone(AssessmentKind, sorted);
        // A retained run goes when every Assessment that named it went.
        Run($"""
            INSERT OR IGNORE INTO {Gone} (Kind, Id)
            SELECT 'i', r.InvocationId FROM main.RetainedInvocations r
            WHERE EXISTS (SELECT 1 FROM main.RetainedInvocationMembers m WHERE m.InvocationId = r.InvocationId
                    AND m.AssessmentId IN (SELECT Id FROM {Gone} WHERE Kind = 'a'))
                AND NOT EXISTS (SELECT 1 FROM main.RetainedInvocationMembers m WHERE m.InvocationId = r.InvocationId
                    AND m.AssessmentId NOT IN (SELECT Id FROM {Gone} WHERE Kind = 'a'));
            """);
        _steps.Add(new AssessmentsStep(phase, sorted, artifacts));
    }

    /// <summary>Records the Before bindings a prune would drop.</summary>
    internal void RecordBindings(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return;
        MarkGone(BindingKind, ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        _steps.Add(new BindingsStep([.. ids.Order()]));
    }

    /// <summary>Records the Trial Jobs, review reports and export bindings a closed Proposal's eviction would drop.</summary>
    internal void RecordJobs(IEnumerable<string> jobIds, IEnumerable<string> reviewReportIds, IEnumerable<string> reportIds)
    {
        var jobs = jobIds.Order(StringComparer.Ordinal).ToArray();
        var reviews = reviewReportIds.Order(StringComparer.Ordinal).ToArray();
        var reports = reportIds.Order(StringComparer.Ordinal).ToArray();
        MarkGone(JobKind, jobs);
        MarkGone(ReviewReportKind, reviews);
        MarkGone(ReportKind, reports);
        _steps.Add(new JobsStep(jobs, reviews, reports));
    }

    /// <summary>Records the closed Proposals whose Difference word detail a prune would drop.</summary>
    internal void RecordDifferenceDrop(IReadOnlyList<string> proposalIds)
    {
        if (proposalIds.Count > 0) _steps.Add(new DifferencesStep([.. proposalIds.Order(StringComparer.Ordinal)]));
    }

    /// <summary>Records every file and folder the release deletes outside the store, so the id covers them.</summary>
    internal void RecordFiles(IEnumerable<string> paths) => _files = [.. paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The files and folders the plan removes outside the store, sorted.</summary>
    internal IReadOnlyList<string> Files => _files;

    /// <summary>The Assessments the plan removes.</summary>
    internal int AssessmentCount => _steps.OfType<AssessmentsStep>().Sum(step => step.Ids.Count);

    private static readonly string[] HashColumns =
        ["MorphologyJson", "CorrectnessJson", "ReadingGradesJson", "AnalysisComparisonJson", "MissedApprovedJson"];

    private static readonly string[] AssessmentHashColumns =
        ["SelectionWordsPayload", "ScopePayload", "WorkDeltaPayload"];

    /// <summary>
    /// An estimate of the store bytes the removed Assessments hold: the lengths of their rows, their words' rows and
    /// the payloads only those words name. Pages shared by b-tree layout are not counted, so a real prune can differ.
    /// </summary>
    internal long EstimateBytes()
    {
        if (AssessmentCount == 0) return 0;
        var gone = $"(SELECT Id FROM {Gone} WHERE Kind = 'a')";
        var words = $"SELECT AssessedWordId FROM main.AssessedWords WHERE AssessmentId IN {gone}";
        long total = RowBytes("Assessments", $"AssessmentId IN {gone}");
        foreach (var table in new[] { "AssessedWords", "PhonologyAssessmentDependencies",
                     "PhonologyAssessmentRows", "PhonologyAssessmentBindings" })
            total += RowBytes(table, $"AssessmentId IN {gone}");
        total += RowBytes("ParsedAnalyses", $"AssessedWordId IN ({words})");
        string Hashes(string condition) => string.Join(" UNION ",
            HashColumns.Select(column => $"SELECT {column} FROM main.AssessedWords WHERE {column} IS NOT NULL AND {condition}")
                .Concat(AssessmentHashColumns.Select(column => $"SELECT {column} FROM main.Assessments WHERE {column} IS NOT NULL AND {condition}")));
        total += RowBytes("AssessmentWordPayloads",
            $"Hash IN ({Hashes($"AssessmentId IN {gone}")}) AND Hash NOT IN ({Hashes($"AssessmentId NOT IN {gone}")} UNION SELECT PayloadHash FROM main.ReviewReportEvents WHERE PayloadHash IS NOT NULL)");
        return total;
    }

    private long RowBytes(string table, string condition)
    {
        var columns = new List<string>();
        using (var info = _connection.CreateCommand())
        {
            info.Transaction = _transaction;
            info.CommandText = $"SELECT name FROM pragma_table_info('{table}');";
            using var reader = info.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(0));
        }
        if (columns.Count == 0) return 0;
        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = $"SELECT COALESCE(SUM({string.Join(" + ", columns.Select(column => $"COALESCE(LENGTH(CAST(\"{column}\" AS BLOB)), 0)"))}), 0) FROM main.{table} WHERE {condition};";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>What a replay deleted: the Assessments and the run artifacts nothing needs any more.</summary>
    internal sealed record Replayed(int Assessments, IReadOnlyList<string> RemovedInvocations);

    /// <summary>
    /// Deletes exactly the recorded steps, in the order they were recorded, while <paramref name="lease"/> is held.
    /// The plan's views are dropped first so the deletes reach the tables.
    /// </summary>
    internal Replayed Replay(ProjectParseLease lease, CancellationToken cancellationToken, Action<string>? progress)
    {
        ArgumentNullException.ThrowIfNull(lease);
        Dispose();
        lease.EnsureHeld(_connection);
        var removed = 0;
        var invocations = new List<string>();
        foreach (var step in _steps)
            switch (step)
            {
                case AssessmentsStep assessments:
                    var deleted = AssessmentRetention.DeleteRecorded(_connection, _transaction!, assessments.Ids,
                        cancellationToken, progress);
                    removed += deleted.Count;
                    invocations.AddRange(assessments.Artifacts.Where(entry => entry.Requires.All(deleted.Contains))
                        .Select(entry => entry.Artifact));
                    break;
                case BindingsStep bindings:
                    foreach (var id in bindings.Ids)
                        ClosedProposalEvidence.Execute(_connection, _transaction!, "DELETE FROM BeforeAssessmentBinding WHERE Id = $id;",
                            id.ToString(CultureInfo.InvariantCulture));
                    break;
                case JobsStep jobs:
                    ClosedProposalEvidence.DeleteJobRows(_connection, _transaction!, jobs.ReportIds, jobs.ReviewReportIds,
                        jobs.JobIds);
                    break;
                case DifferencesStep differences:
                    ProposalDifferenceRetention.DropForProposals(_connection, _transaction!, differences.ProposalIds);
                    break;
            }
        return new Replayed(removed, [.. invocations.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>Drops the views and the gone table, so the connection reads the tables again.</summary>
    public void Dispose()
    {
        if (!_shadowing) return;
        _shadowing = false;
        DropViews();
        Run("DROP TABLE IF EXISTS temp.PlanGone;");
    }

    private void DropViews()
    {
        foreach (var (table, _) in Views) Run($"DROP VIEW IF EXISTS temp.{table};");
    }

    private void MarkGone(string kind, IEnumerable<string> ids)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = $"INSERT OR IGNORE INTO {Gone} (Kind, Id) VALUES ($kind, $id);";
        command.Parameters.AddWithValue("$kind", kind);
        var idParameter = command.Parameters.AddWithValue("$id", "");
        foreach (var id in ids)
        {
            idParameter.Value = id;
            command.ExecuteNonQuery();
        }
    }

    private void Run(string sql)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
