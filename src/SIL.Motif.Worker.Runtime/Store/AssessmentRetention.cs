using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The one rule for which of a Proposal's Assessments may be removed: only those nothing else still needs.
/// </summary>
/// <remarks>
/// An Assessment is kept when a Report cites it, a pin or a retained invocation holds it, it is the project's
/// current Assessment, or a surviving Assessment names it as the measurement it replaces, transitively. Removal
/// never rewrites a surviving row: a Report keeps its frozen binding and a replacement keeps its lineage (ADR 0020),
/// and an Assessment is never detached from its Proposal, because one without a Proposal is Baseline evidence.
/// A frozen Parsimony Report cites its saved Assessment inputs. A saved Difference cites its two Assessments by id
/// but carries what it needs by value, so it keeps neither alive (ADR 0021).
/// </remarks>
internal static class AssessmentRetention
{
    private static readonly JsonSerializerOptions ParsimonyJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    // Journals take about 0.5 KB of memory for each word removed, so about 50 MB at this many stored words.
    internal const int LargeRemovalWords = 100_000;

    /// <summary>
    /// For a store of more than <paramref name="largeRemovalWords"/> words, keeps temporary data on disk until the result is
    /// disposed; a smaller store gets null. It must come before the removal's transaction.
    /// </summary>
    internal static IDisposable? TemporaryFilesForRemoval(SqliteConnection connection,
        int largeRemovalWords = LargeRemovalWords)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT 1 FROM WordResults LIMIT 1 OFFSET {largeRemovalWords};";
        return command.ExecuteScalar() is null ? null : MotifSqliteConnection.UseTemporaryFiles(connection);
    }

    /// <summary>
    /// Removes the removable Assessments recorded against <paramref name="proposalId"/>, apart from
    /// <paramref name="exceptAssessmentId"/>, inside the caller's transaction, and returns how many it removed.
    /// </summary>
    public static int SweepProposal(SqliteConnection connection, SqliteTransaction transaction, string proposalId,
        string? exceptAssessmentId)
    {
        var removable = ReadIds(connection, transaction,
            "SELECT AssessmentId FROM Assessments WHERE ProposalId = $proposalId " +
            "AND ($exceptId IS NULL OR AssessmentId != $exceptId);",
            ("$proposalId", proposalId), ("$exceptId", exceptAssessmentId));
        if (removable.Count == 0) return 0;

        removable.ExceptWith(ReadIds(connection, transaction, """
            SELECT AssessmentId FROM Reports WHERE AssessmentId IS NOT NULL
            UNION SELECT AssessmentId FROM AssessmentPins
            UNION SELECT AssessmentId FROM BeforeAssessmentBinding
            UNION SELECT AssessmentId FROM RetainedInvocationMembers
            UNION SELECT CurrentAssessmentId FROM MotifMetadata WHERE CurrentAssessmentId IS NOT NULL;
            """));
        removable.ExceptWith(ReadFrozenReportAssessmentIds(connection, transaction));
        removable.ExceptWith(ReadJsonReferences(connection, transaction,
            "SELECT InputReferencesJson FROM ReviewReports WHERE InputReferencesJson != '[]';",
            ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments;")));
        var all = ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments;");
        removable.ExceptWith(ReadJsonReferences(connection, transaction,
            "SELECT ProvenanceJson FROM ReviewReports WHERE ProvenanceJson IS NOT NULL;", all));
        removable.ExceptWith(ReadJsonReferences(connection, transaction,
            "SELECT InputJson FROM Jobs JOIN JobPayloads USING (JobId) WHERE Kind IN ('trial', 'parsimony-report') " +
            "AND Status IN ('queued', 'running', 'waiting-for-baseline', 'waiting-for-project-host');", all));
        var replacements = ReadPairs(connection, transaction,
            "SELECT AssessmentId, ReplacesAssessmentId FROM Assessments WHERE ReplacesAssessmentId IS NOT NULL;");
        var bases = ReadPairs(connection, transaction,
            "SELECT AssessmentId, BaseAssessmentId FROM Assessments WHERE BaseAssessmentId IS NOT NULL;");
        for (var kept = true; kept;)
        {
            kept = false;
            foreach (var (replacement, root) in replacements)
                if (!removable.Contains(replacement) && removable.Remove(root)) kept = true;
            foreach (var (delta, root) in bases)
                if (!removable.Contains(delta) && removable.Remove(root)) kept = true;
        }
        if (removable.Count == 0) return 0;

        return DeleteAssessments(connection, transaction, removable, removeInvocations: false).Count;
    }

    /// <summary>Prunes unreferenced standalone Assessments while the project parse lease is held.</summary>
    public static int SweepStandalone(SqliteConnection connection, SqliteTransaction transaction,
        ProjectParseLease lease, int keepPerKind, IReadOnlyCollection<string> currentEvidence) =>
        SweepStandalone(connection, transaction, lease, keepPerKind, currentEvidence, out _);

    /// <summary>How many standalone Assessments of each kind <c>store prune</c> and every release keep (0 superseded); not a setting.</summary>
    internal const int StandaloneRetainedPerKind = 1;

    /// <summary>The Proposal statuses whose Assessments nothing still needs once they are not cited.</summary>
    private const string ClosedStatuses = "('applied', 'rejected', 'withdrawn', 'superseded')";

    /// <summary>
    /// Removes the removable standalone Assessments one at a time, checking <paramref name="cancellationToken"/> between
    /// Assessments and reporting each removal to <paramref name="progress"/>. A stopped sweep has removed whole
    /// Assessments only, so the caller may commit what it did; <paramref name="removedInvocations"/> names only the
    /// artifacts of Assessments that were removed.
    /// </summary>
    public static int SweepStandalone(SqliteConnection connection, SqliteTransaction transaction,
        ProjectParseLease lease, int keepPerKind, IReadOnlyCollection<string> currentEvidence,
        out IReadOnlyList<string> removedInvocations, CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.EnsureHeld(connection);
        using var plan = new RetentionPlan(connection, transaction);
        PlanStandalone(connection, transaction, plan, keepPerKind, currentEvidence, out _, cancellationToken, progress);
        var replayed = plan.Replay(lease, cancellationToken, progress);
        removedInvocations = replayed.RemovedInvocations;
        return replayed.Assessments;
    }

    /// <summary>Records what a standalone sweep would remove, deleting nothing.</summary>
    internal static int PlanStandalone(SqliteConnection connection, SqliteTransaction transaction, RetentionPlan plan,
        int keepPerKind, IReadOnlyCollection<string> currentEvidence, out IReadOnlyList<string> removedInvocations,
        CancellationToken cancellationToken = default, Action<string>? progress = null, RetentionCache? cache = null)
    {
        removedInvocations = [];
        ArgumentOutOfRangeException.ThrowIfNegative(keepPerKind);
        ArgumentNullException.ThrowIfNull(currentEvidence);
        plan.RecordBindings(BeforeAssessmentBindingRepository.Prunable(connection, transaction));
        var all = cache?.AllIds ?? ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments;");
        var removable = ReadStandaloneRemovable(connection, transaction, keepPerKind);
        var artifacts = new List<(string Artifact, string[] Requires)>();
        var deleted = RemoveUnneeded(connection, transaction, removable, currentEvidence, all, artifacts,
            cancellationToken, progress, plan, "standalone", cache);
        var count = deleted.Count;
        removedInvocations = artifacts.Where(entry => entry.Requires.All(deleted.Contains))
            .Select(entry => entry.Artifact).Distinct(StringComparer.Ordinal).ToArray();
        return count;
    }

    /// <summary>
    /// The Selection name of a run that parsed words with no saved Baseline parse. Such a run is always retained: it holds
    /// only words no other run held, so evicting it would have a later Trial parse them again.
    /// </summary>
    internal const string BaselineRowRepairSelection = "baseline-row-repair";

    /// <summary>
    /// The Selection name of a Trial's internal before-side measurement. Retention treats it as normal
    /// standalone evidence rather than a user pasted-words run, so superseded Trial-before runs still prune.
    /// </summary>
    internal const string TrialBeforeSelection = "trial-before";

    // Keeps newest and widest runs, current pasted-words runs, wider prior runs until surpassed, and repairs.
    private static HashSet<string> ReadStandaloneRemovable(SqliteConnection connection, SqliteTransaction transaction,
        int keepPerKind)
    {
        if (keepPerKind == 0)
            return ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments WHERE ProposalId IS NULL;");

        var removable = new HashSet<string>(StringComparer.Ordinal);
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var keptPerKind = new Dictionary<string, int>(StringComparer.Ordinal);
        var maxWordsByKind = new Dictionary<string, (string AssessmentId, long WordCount)>(StringComparer.Ordinal);
        var maxCurrentWords = 0L;
        var bestPriorByKind = new Dictionary<string, (string AssessmentId, long WordCount)>(StringComparer.Ordinal);
        var pastedWordsIds = ReadPastedWordsAssessmentIds(connection, transaction);

        using (var command = Command(connection, transaction, """
            SELECT a.AssessmentId, a.Kind, a.SubjectKind,
                   CASE
                       WHEN NOT EXISTS (SELECT 1 FROM Baselines) THEN 1
                       WHEN json_valid(a.BaselineToken)
                            AND COALESCE(json_extract(a.BaselineToken, '$.SemanticSnapshotDigest'), json_extract(a.BaselineToken, '$.semanticSnapshotDigest')) IS NOT NULL
                            AND EXISTS (
                                SELECT 1 FROM Baselines b
                                WHERE b.SemanticSnapshotDigest = COALESCE(json_extract(a.BaselineToken, '$.SemanticSnapshotDigest'), json_extract(a.BaselineToken, '$.semanticSnapshotDigest'))
                                  AND (COALESCE(json_extract(a.BaselineToken, '$.ProjectIdentity'), json_extract(a.BaselineToken, '$.projectIdentity')) IS NULL
                                       OR b.ProjectIdentity = COALESCE(json_extract(a.BaselineToken, '$.ProjectIdentity'), json_extract(a.BaselineToken, '$.projectIdentity')))
                                  AND (COALESCE(json_extract(a.BaselineToken, '$.ProjectionVersion'), json_extract(a.BaselineToken, '$.projectionVersion')) IS NULL
                                       OR b.ProjectionVersion = COALESCE(json_extract(a.BaselineToken, '$.ProjectionVersion'), json_extract(a.BaselineToken, '$.projectionVersion')))
                            ) THEN 1
                       WHEN json_valid(a.BaselineToken)
                            AND COALESCE(json_extract(a.BaselineToken, '$.BundleDigest'), json_extract(a.BaselineToken, '$.bundleDigest')) IS NOT NULL
                            AND COALESCE(json_extract(a.BaselineToken, '$.BundleDigest'), json_extract(a.BaselineToken, '$.bundleDigest'))
                                NOT IN (SELECT BundleDigest FROM Baselines) THEN 0
                       ELSE 1
                   END AS IsCurrent,
                   a.LayerId,
                   a.SelectionName
            FROM Assessments a
            WHERE a.ProposalId IS NULL
            ORDER BY a.SavedUtc DESC, a.AssessmentId DESC;
            """))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var kind = reader.GetString(1);
                var subjectKind = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                var isCurrent = reader.GetInt64(3) != 0;
                var wordCount = reader.IsDBNull(4) ? 0 : WordLayers.Count(connection, transaction, reader.GetInt64(4));
                removable.Add(id);
                if (!reader.IsDBNull(5) && reader.GetString(5) == BaselineRowRepairSelection)
                    keep.Add(id);
                if (isCurrent)
                {
                    if (subjectKind == "words" && pastedWordsIds.Contains(id))
                        keep.Add(id);
                    var count = keptPerKind.GetValueOrDefault(kind);
                    if (count < keepPerKind)
                    {
                        keptPerKind[kind] = count + 1;
                        keep.Add(id);
                    }
                    if (subjectKind == "words" && wordCount > 0)
                    {
                        if (!maxWordsByKind.TryGetValue(kind, out var best) || wordCount > best.WordCount)
                            maxWordsByKind[kind] = (id, wordCount);
                        if (wordCount > maxCurrentWords) maxCurrentWords = wordCount;
                    }
                }
                else if (subjectKind == "words" && wordCount > 0)
                {
                    // Rows arrive SavedUtc DESC, AssessmentId DESC, so strict > retains the newest max-word run per Kind.
                    if (!bestPriorByKind.TryGetValue(kind, out var current) || wordCount > current.WordCount)
                        bestPriorByKind[kind] = (id, wordCount);
                }
            }
        }
        foreach (var best in maxWordsByKind.Values) keep.Add(best.AssessmentId);
        // Compare per Kind when current Baseline has it; else compare to max current words across Kinds.
        foreach (var (kind, prior) in bestPriorByKind)
        {
            var threshold = maxWordsByKind.TryGetValue(kind, out var currentBest) ? currentBest.WordCount : maxCurrentWords;
            if (prior.WordCount > threshold) keep.Add(prior.AssessmentId);
        }
        removable.ExceptWith(keep);
        return removable;
    }

    private static HashSet<string> ReadPastedWordsAssessmentIds(SqliteConnection connection, SqliteTransaction transaction)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var command = Command(connection, transaction, """
            SELECT m.AssessmentId, r.SelectionDescriptorJson
            FROM RetainedInvocationMembers m
            JOIN RetainedInvocations r ON r.InvocationId = m.InvocationId
            JOIN Assessments a ON a.AssessmentId = m.AssessmentId
            WHERE a.ProposalId IS NULL AND a.SubjectKind = 'words'
              AND (a.SelectionName IS NULL OR a.SelectionName != $trialBefore);
            """);
        command.Parameters.AddWithValue("$trialBefore", TrialBeforeSelection);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1) && IsPastedWordsOnlySelection(reader.GetString(1)))
                ids.Add(reader.GetString(0));
        }
        return ids;
    }

    /// <summary>
    /// True when the stored selection descriptor represents a pasted-words-only run: no Texts, not all wordforms,
    /// not a retry, and a positive <c>pasted-words</c> source count (which survives payload compaction when
    /// <c>PastedWords</c> itself is stripped for size).
    /// </summary>
    internal static bool IsPastedWordsOnlySelection(string? selectionDescriptorJson)
    {
        if (string.IsNullOrWhiteSpace(selectionDescriptorJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(selectionDescriptorJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (TryGetPropertyIgnoreCase(root, "AllWordforms", out var allWordforms) &&
                allWordforms.ValueKind == JsonValueKind.True)
                return false;
            if (TryGetPropertyIgnoreCase(root, "RetryFailed", out var retryFailed) &&
                retryFailed.ValueKind == JsonValueKind.True)
                return false;
            if (TryGetPropertyIgnoreCase(root, "RetryWorkOver", out var retryWorkOver) &&
                retryWorkOver.ValueKind != JsonValueKind.Null)
                return false;
            if (TryGetPropertyIgnoreCase(root, "TextIds", out var textIds) &&
                textIds.ValueKind == JsonValueKind.Array && textIds.GetArrayLength() > 0)
                return false;
            if (!TryGetPropertyIgnoreCase(root, "SourceCounts", out var sourceCounts) ||
                sourceCounts.ValueKind != JsonValueKind.Array)
                return false;

            var hasPasted = false;
            foreach (var entry in sourceCounts.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var source = TryGetPropertyIgnoreCase(entry, "Source", out var sourceEl) &&
                    sourceEl.ValueKind == JsonValueKind.String ? sourceEl.GetString() : null;
                var count = TryGetPropertyIgnoreCase(entry, "Count", out var countEl) &&
                    countEl.TryGetInt64(out var parsed) ? parsed : 0;
                if (count <= 0) continue;
                if (string.Equals(source, "pasted-words", StringComparison.Ordinal))
                    hasPasted = true;
                else
                    return false;
            }
            return hasPasted;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>
    /// Removes the Assessments that only a superseded Trial recorded: those a completed Trial's result names, owned by
    /// its Proposal, once a newer completed Trial that covers its kinds and words exists (<see cref="SupersededTrials"/>). Everything the latest Trial, a Receipt, a
    /// Report, a pin, a Before binding or an active job still names stays. <paramref name="removedInvocations"/> names
    /// the run directories nothing else needs, for the caller to delete after the transaction commits.
    /// </summary>
    public static int SweepSupersededTrials(SqliteConnection connection, SqliteTransaction transaction,
        ProjectParseLease lease, out IReadOnlyList<string> removedInvocations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.EnsureHeld(connection);
        using var plan = new RetentionPlan(connection, transaction);
        PlanSupersededTrials(connection, transaction, plan, out _, cancellationToken);
        var replayed = plan.Replay(lease, cancellationToken, null);
        removedInvocations = replayed.RemovedInvocations;
        return replayed.Assessments;
    }

    /// <summary>Records what <see cref="SweepSupersededTrials"/> would remove, deleting nothing.</summary>
    internal static int PlanSupersededTrials(SqliteConnection connection, SqliteTransaction transaction, RetentionPlan plan,
        out IReadOnlyList<string> removedInvocations, CancellationToken cancellationToken = default, RetentionCache? cache = null)
    {
        removedInvocations = [];
        cancellationToken.ThrowIfCancellationRequested();
        var all = cache?.AllIds ?? ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments;");
        var removable = ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments WHERE ProposalId IS NOT NULL;");
        var superseded = cache?.GetSupersededTrials() ?? SupersededTrials.Find(connection, transaction);
        removable.IntersectWith(superseded.SelectMany(trial => trial.AssessmentIds));
        if (removable.Count == 0) return 0;
        var artifacts = new List<(string Artifact, string[] Requires)>();
        var deleted = RemoveUnneeded(connection, transaction, removable, [], all, artifacts, cancellationToken, null,
            plan, "trials", cache);
        removedInvocations = artifacts.Where(entry => entry.Requires.All(deleted.Contains))
            .Select(entry => entry.Artifact).Distinct(StringComparer.Ordinal).ToArray();
        return deleted.Count;
    }

    /// <summary>
    /// Removes the Assessments recorded against the given closed Proposals that nothing else still needs. Whatever an
    /// open Proposal, a Report, a pin, a Before binding, an active job or a Receipt still names stays.
    /// <paramref name="removedInvocations"/> names the run directories nothing else needs, for the caller to delete
    /// after the transaction commits.
    /// </summary>
    public static int SweepClosedProposals(SqliteConnection connection, SqliteTransaction transaction,
        ProjectParseLease lease, IReadOnlyCollection<string> proposalIds, IReadOnlyCollection<string> currentEvidence,
        out IReadOnlyList<string> removedInvocations)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.EnsureHeld(connection);
        using var plan = new RetentionPlan(connection, transaction);
        PlanClosedProposals(connection, transaction, plan, proposalIds, currentEvidence, out _);
        var replayed = plan.Replay(lease, default, null);
        removedInvocations = replayed.RemovedInvocations;
        return replayed.Assessments;
    }

    /// <summary>Records what <see cref="SweepClosedProposals"/> would remove, deleting nothing.</summary>
    internal static int PlanClosedProposals(SqliteConnection connection, SqliteTransaction transaction, RetentionPlan plan,
        IReadOnlyCollection<string> proposalIds, IReadOnlyCollection<string> currentEvidence,
        out IReadOnlyList<string> removedInvocations, RetentionCache? cache = null)
    {
        removedInvocations = [];
        if (proposalIds.Count == 0) return 0;
        var owners = proposalIds.ToHashSet(StringComparer.Ordinal);
        var all = cache?.AllIds ?? ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments;");
        var removable = new HashSet<string>(StringComparer.Ordinal);
        using (var command = Command(connection, transaction,
                   "SELECT AssessmentId, ProposalId FROM Assessments WHERE ProposalId IS NOT NULL;"))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (owners.Contains(reader.GetString(1))) removable.Add(reader.GetString(0));
        if (removable.Count == 0) return 0;
        var artifacts = new List<(string Artifact, string[] Requires)>();
        var deleted = RemoveUnneeded(connection, transaction, removable, currentEvidence, all, artifacts, default, null,
            plan, "closed", cache);
        removedInvocations = artifacts.Where(entry => entry.Requires.All(deleted.Contains))
            .Select(entry => entry.Artifact).Distinct(StringComparer.Ordinal).ToArray();
        return deleted.Count;
    }

    /// <summary>The bytes of pages the store uses, free pages inside the file not counted.</summary>
    internal static long BytesInUse(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count, pragma_freelist_count, pragma_page_size;";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    // Deletes the candidates nothing needs.
    private static HashSet<string> RemoveUnneeded(SqliteConnection connection, SqliteTransaction transaction,
        HashSet<string> removable, IReadOnlyCollection<string> currentEvidence,
        HashSet<string> all, List<(string Artifact, string[] Requires)> artifacts, CancellationToken cancellationToken,
        Action<string>? progress, RetentionPlan plan, string phase, RetentionCache? cache)
    {
        if (removable.Count == 0) return [];
        var holds = cache is not null ? cache.GetHolds(currentEvidence) : Holds(connection, transaction, currentEvidence, all);
        foreach (var (_, held) in holds) removable.ExceptWith(held);
        var invocationMembers = cache is not null
            ? cache.KeepLineage(removable)
            : KeepLineage(connection, transaction, removable, all);
        if (removable.Count == 0) return [];
        // An artifact goes only when every Assessment needing it was removed.
        var found = new List<(string Artifact, string[] Requires)>();
        foreach (var (assessment, invocation) in ReadPairs(connection, transaction,
                     "SELECT AssessmentId, InvocationId FROM Assessments WHERE InvocationId IS NOT NULL;"))
            if (removable.Contains(assessment)) found.Add((invocation, [assessment]));
        foreach (var (invocation, artifact) in ReadPairs(connection, transaction,
                     "SELECT InvocationId, ArtifactInvocationId FROM RetainedInvocations;"))
            if (invocationMembers.TryGetValue(invocation, out var members) && members.All(removable.Contains))
                found.Add((artifact, members));
        foreach (var (assessment, retry) in ReadPairs(connection, transaction, """
                     SELECT a.AssessmentId, json_extract(i.EvidenceJson, '$.StoppedWordRetry.RetryInvocationId')
                     FROM Assessments a JOIN AssessmentInvocations i ON a.InvocationId = i.InvocationId
                     WHERE json_extract(i.EvidenceJson, '$.StoppedWordRetry.RetryInvocationId') IS NOT NULL;
                     """))
            if (removable.Contains(assessment)) found.Add((retry, [assessment]));
        plan.RecordAssessments(phase, removable, found);
        cache?.MarkAssessmentsRemoved(removable);
        artifacts.AddRange(found);
        return removable;
    }

    /// <summary>Deletes exactly the Assessments a plan recorded, with the runs only they named.</summary>
    internal static HashSet<string> DeleteRecorded(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyCollection<string> ids, CancellationToken cancellationToken, Action<string>? progress) =>
        DeleteAssessments(connection, transaction, [.. ids], removeInvocations: true, cancellationToken, progress);

    // A Trial Job's citations stay needed while it is active or its Proposal is undecided, unless superseded.
    private static string TrialJobsThatHold(IEnumerable<string> superseded) => $"""
        FROM Jobs j WHERE j.Kind = 'trial' AND j.JobId NOT IN ({string.Join(",", superseded.Select(id => $"'{id.Replace("'", "''")}'").Append("''"))})
            AND (j.Status IN {ActiveJobStatuses} OR NOT EXISTS (
            SELECT 1 FROM Proposals p WHERE p.Status IN {ClosedStatuses} AND p.ProposalId = j.TrialProposalId))
        """;

    private const string ActiveJobStatuses = "('queued', 'running', 'waiting-for-baseline', 'waiting-for-project-host')";

    // The Assessments each retention reason holds directly, before lineage; store prune reports these reasons.
    private static List<(string Reason, HashSet<string> Ids)> Holds(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyCollection<string> currentEvidence, HashSet<string> all)
    {
        var current = currentEvidence.ToHashSet(StringComparer.Ordinal);
        current.UnionWith(ReadIds(connection, transaction,
            "SELECT CurrentAssessmentId FROM MotifMetadata WHERE CurrentAssessmentId IS NOT NULL;"));
        var superseded = SupersededTrials.Find(connection, transaction).Select(trial => trial.JobId)
            .Concat(SupersededTrials.FindReleasedReportJobs(connection, transaction, all))
            .Distinct(StringComparer.Ordinal).ToArray();
        var supersededSql = string.Join(",", superseded.Select(id => $"'{id.Replace("'", "''")}'").Append("''"));
        var reports = ReadIds(connection, transaction, "SELECT AssessmentId FROM Reports WHERE AssessmentId IS NOT NULL;");
        reports.UnionWith(ReadFrozenReportAssessmentIds(connection, transaction));
        reports.UnionWith(ReadJsonReferences(connection, transaction,
            $"SELECT InputReferencesJson FROM ReviewReports WHERE InputReferencesJson != '[]' AND TrialJobId NOT IN ({supersededSql});", all));
        reports.UnionWith(ReadJsonReferences(connection, transaction,
            $"SELECT ProvenanceJson FROM ReviewReports WHERE ProvenanceJson IS NOT NULL AND TrialJobId NOT IN ({supersededSql});", all));
        var record = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (sql, mayBeGzip) in new[]
        {
            ("SELECT ProposalJson FROM ProposalRevisions;", true),
            ("SELECT DraftJson FROM Proposals WHERE DraftJson IS NOT NULL;", false),
            ("SELECT AnchorJson FROM Proposals WHERE AnchorJson IS NOT NULL;", false),
            ("SELECT ReceiptJson FROM Receipts;", false),
        })
            record.UnionWith(ReadJsonReferences(connection, transaction, sql, all, mayBeGzip));
        var holding = TrialJobsThatHold(superseded);
        var trials = ReadJsonReferences(connection, transaction, $"SELECT {JobRepository.InputJsonOf("j.JobId")} {holding};", all);
        trials.UnionWith(ReadJsonReferences(connection, transaction,
            $"SELECT j.ResultJson {holding} AND j.ResultJson IS NOT NULL;", all));
        return
        [
            ("current", current),
            ("pinned", ReadIds(connection, transaction, "SELECT AssessmentId FROM AssessmentPins;")),
            ("report", reports),
            ("openTrial", trials),
            ("activeJob", ReadJsonReferences(connection, transaction,
                $"SELECT InputJson FROM Jobs JOIN JobPayloads USING (JobId) WHERE Kind = 'parsimony-report' AND Status IN {ActiveJobStatuses};",
                all)),
            ("proposalRecord", record),
            ("beforeBinding", ReadIds(connection, transaction, "SELECT AssessmentId FROM BeforeAssessmentBinding;")),
        ];
    }

    // Keeps whatever a surviving Assessment or retained invocation still links to; returns the invocation members.
    private static Dictionary<string, string[]> KeepLineage(SqliteConnection connection, SqliteTransaction transaction,
        HashSet<string> removable, HashSet<string> all)
    {
        var replacements = ReadPairs(connection, transaction,
            "SELECT AssessmentId, ReplacesAssessmentId FROM Assessments WHERE ReplacesAssessmentId IS NOT NULL;");
        var bases = ReadPairs(connection, transaction,
            "SELECT AssessmentId, BaseAssessmentId FROM Assessments WHERE BaseAssessmentId IS NOT NULL;");
        var invocationMembers = ReadPairs(connection, transaction,
            "SELECT InvocationId, AssessmentId FROM RetainedInvocationMembers;")
            .GroupBy(pair => pair.Replacement, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Root).ToArray(), StringComparer.Ordinal);
        var invocationReferences = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using (var command = Command(connection, transaction,
                   "SELECT InvocationId, SelectionDescriptorJson FROM RetainedInvocations;"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) invocationReferences.Add(reader.GetString(0), References(reader.GetString(1), all));
        var assessmentReferences = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using (var command = Command(connection, transaction, "SELECT AssessmentId, ScopeJson FROM Assessments;"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) assessmentReferences.Add(reader.GetString(0), References(reader.GetString(1), all));

        bool changed;
        do
        {
            changed = false;
            foreach (var (replacement, root) in replacements)
                if (!removable.Contains(replacement) && removable.Remove(root)) changed = true;
            foreach (var (delta, root) in bases)
                if (!removable.Contains(delta) && removable.Remove(root)) changed = true;
            foreach (var (assessment, references) in assessmentReferences)
                if (!removable.Contains(assessment))
                    foreach (var reference in references) if (removable.Remove(reference)) changed = true;
            foreach (var (invocation, members) in invocationMembers)
            {
                if (members.All(removable.Contains)) continue;
                foreach (var member in members) if (removable.Remove(member)) changed = true;
                if (!invocationReferences.TryGetValue(invocation, out var references))
                    throw new InvalidDataException("A retained invocation is missing its aggregate.");
                foreach (var reference in references) if (removable.Remove(reference)) changed = true;
            }
        } while (changed);
        return invocationMembers;
    }

    /// <summary>
    /// Counts the surviving Assessments by the first reason that keeps them: an undecided Proposal's evidence, a
    /// direct hold, a link from other kept evidence, or <c>withinLimits</c> when nothing needs it but the count caps
    /// left it.
    /// </summary>
    internal static IReadOnlyDictionary<string, int> ExplainKept(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyCollection<string> currentEvidence, RetentionCache? cache = null)
    {
        var all = cache?.AllIds ?? ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments;");
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var left = new HashSet<string>(all, StringComparer.Ordinal);
        Take("openProposal", ReadIds(connection, transaction, $"""
            SELECT a.AssessmentId FROM Assessments a JOIN Proposals p ON p.ProposalId = a.ProposalId
            WHERE p.Status NOT IN {ClosedStatuses};
            """));
        var holds = cache is not null ? cache.GetHolds(currentEvidence) : Holds(connection, transaction, currentEvidence, all);
        foreach (var (reason, held) in holds) Take(reason, held);
        var unlinked = new HashSet<string>(left, StringComparer.Ordinal);
        if (cache is not null) cache.KeepLineage(unlinked);
        else KeepLineage(connection, transaction, unlinked, all);
        Take("lineage", left.Where(id => !unlinked.Contains(id)).ToHashSet(StringComparer.Ordinal));
        Take("withinLimits", left.ToHashSet(StringComparer.Ordinal));
        return counts;

        void Take(string reason, HashSet<string> ids)
        {
            var taken = left.Count(ids.Contains);
            if (taken == 0) return;
            left.ExceptWith(ids);
            counts[reason] = taken;
        }
    }

    /// <summary>
    /// Caches parsed Assessment citation scans and lineage edges for one retention walk so large JSON columns are
    /// parsed once instead of once per retention phase. Updates in memory as phases hide rows in <see cref="RetentionPlan"/>.
    /// </summary>
    internal sealed class RetentionCache(SqliteConnection connection, SqliteTransaction transaction)
    {
        private readonly HashSet<string> _all = ReadIds(connection, transaction, "SELECT AssessmentId FROM Assessments;");
        private readonly HashSet<string> _hiddenJobs = new(StringComparer.Ordinal);
        private readonly HashSet<string> _hiddenReviewReports = new(StringComparer.Ordinal);
        private List<SupersededTrials.Trial>? _supersededTrials;
        private HashSet<string>? _releasedReportJobs;
        private bool _holdsLoaded;
        private HashSet<string> _currentMetadata = [];
        private HashSet<string> _pinned = [];
        private HashSet<string> _staticReports = [];
        private List<(string ReportId, string TrialJobId, HashSet<string> Refs)> _reviewReportRefs = [];
        private HashSet<string> _proposalRecord = [];
        private HashSet<string> _beforeBinding = [];
        private List<(string JobId, bool IsTrial, HashSet<string> Refs)> _jobRefs = [];
        private bool _lineageLoaded;
        private List<(string Replacement, string Root)> _replacements = [];
        private List<(string Replacement, string Root)> _bases = [];
        private Dictionary<string, List<string>> _invocationMembers = new(StringComparer.Ordinal);
        private Dictionary<string, HashSet<string>> _invocationReferences = new(StringComparer.Ordinal);
        private Dictionary<string, HashSet<string>> _assessmentReferences = new(StringComparer.Ordinal);

        internal HashSet<string> AllIds => _all;

        internal IReadOnlyList<SupersededTrials.Trial> GetSupersededTrials()
        {
            _supersededTrials ??= SupersededTrials.Find(connection, transaction).ToList();
            return _supersededTrials;
        }

        private HashSet<string> GetReleasedReportJobs()
        {
            _releasedReportJobs ??= SupersededTrials.FindReleasedReportJobs(connection, transaction, _all);
            return _releasedReportJobs;
        }

        internal void MarkAssessmentsRemoved(HashSet<string> removed)
        {
            if (removed.Count == 0) return;
            _all.ExceptWith(removed);
            _releasedReportJobs = null;
            if (_lineageLoaded)
            {
                _replacements.RemoveAll(pair => removed.Contains(pair.Replacement));
                _bases.RemoveAll(pair => removed.Contains(pair.Replacement));
                foreach (var id in removed) _assessmentReferences.Remove(id);
                foreach (var (_, members) in _invocationMembers)
                    members.RemoveAll(removed.Contains);
            }
        }

        internal void MarkJobsRemoved(IEnumerable<string> jobIds, IEnumerable<string> reviewReportIds)
        {
            var knownSuperseded = _supersededTrials?.Select(trial => trial.JobId).ToHashSet(StringComparer.Ordinal);
            var invalidateSuperseded = false;
            foreach (var id in jobIds)
                if (_hiddenJobs.Add(id) && knownSuperseded is not null && !knownSuperseded.Contains(id))
                    invalidateSuperseded = true;
            var anyReports = false;
            foreach (var id in reviewReportIds)
            {
                _hiddenReviewReports.Add(id);
                anyReports = true;
            }
            if (anyReports) _releasedReportJobs = null;
            if (_supersededTrials is not null)
            {
                if (invalidateSuperseded) _supersededTrials = null;
                else _supersededTrials.RemoveAll(trial => _hiddenJobs.Contains(trial.JobId));
            }
            if (_releasedReportJobs is not null)
                _releasedReportJobs.ExceptWith(_hiddenJobs);
        }

        internal List<(string Reason, HashSet<string> Ids)> GetHolds(IReadOnlyCollection<string> currentEvidence)
        {
            EnsureHoldsLoaded();
            var supersededIds = GetSupersededTrials().Select(trial => trial.JobId).ToHashSet(StringComparer.Ordinal);
            supersededIds.UnionWith(GetReleasedReportJobs());
            var current = currentEvidence.ToHashSet(StringComparer.Ordinal);
            current.UnionWith(_currentMetadata);
            var reports = new HashSet<string>(_staticReports, StringComparer.Ordinal);
            foreach (var (reportId, trialJobId, refs) in _reviewReportRefs)
                if (!_hiddenReviewReports.Contains(reportId) && !supersededIds.Contains(trialJobId))
                    reports.UnionWith(refs);
            var trials = new HashSet<string>(StringComparer.Ordinal);
            var activeJobs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (jobId, isTrial, refs) in _jobRefs)
            {
                if (_hiddenJobs.Contains(jobId)) continue;
                if (isTrial)
                {
                    if (!supersededIds.Contains(jobId)) trials.UnionWith(refs);
                }
                else
                {
                    activeJobs.UnionWith(refs);
                }
            }
            return
            [
                ("current", current),
                ("pinned", _pinned),
                ("report", reports),
                ("openTrial", trials),
                ("activeJob", activeJobs),
                ("proposalRecord", _proposalRecord),
                ("beforeBinding", _beforeBinding),
            ];
        }

        internal Dictionary<string, string[]> KeepLineage(HashSet<string> removable)
        {
            EnsureLineageLoaded();
            var snapshot = new Dictionary<string, string[]>(_invocationMembers.Count, StringComparer.Ordinal);
            foreach (var (invocation, members) in _invocationMembers)
                if (members.Count > 0) snapshot[invocation] = [.. members];
            bool changed;
            do
            {
                changed = false;
                foreach (var (replacement, root) in _replacements)
                    if (!removable.Contains(replacement) && removable.Remove(root)) changed = true;
                foreach (var (delta, root) in _bases)
                    if (!removable.Contains(delta) && removable.Remove(root)) changed = true;
                foreach (var (assessment, references) in _assessmentReferences)
                    if (!removable.Contains(assessment))
                        foreach (var reference in references)
                            if (removable.Remove(reference)) changed = true;
                foreach (var (invocation, members) in snapshot)
                {
                    if (members.All(removable.Contains)) continue;
                    foreach (var member in members)
                        if (removable.Remove(member)) changed = true;
                    if (!_invocationReferences.TryGetValue(invocation, out var references))
                        throw new InvalidDataException("A retained invocation is missing its aggregate.");
                    foreach (var reference in references)
                        if (removable.Remove(reference)) changed = true;
                }
            } while (changed);
            return snapshot;
        }

        private void EnsureHoldsLoaded()
        {
            if (_holdsLoaded) return;
            _holdsLoaded = true;
            _currentMetadata = ReadIds(connection, transaction,
                "SELECT CurrentAssessmentId FROM MotifMetadata WHERE CurrentAssessmentId IS NOT NULL;");
            _pinned = ReadIds(connection, transaction, "SELECT AssessmentId FROM AssessmentPins;");
            _beforeBinding = ReadIds(connection, transaction, "SELECT AssessmentId FROM BeforeAssessmentBinding;");
            _staticReports = ReadIds(connection, transaction, "SELECT AssessmentId FROM Reports WHERE AssessmentId IS NOT NULL;");
            _staticReports.UnionWith(ReadFrozenReportAssessmentIds(connection, transaction));
            ReadKeyedReviewReportRefs(_reviewReportRefs,
                "SELECT ReportId, TrialJobId, InputReferencesJson FROM ReviewReports WHERE InputReferencesJson != '[]';");
            ReadKeyedReviewReportRefs(_reviewReportRefs,
                "SELECT ReportId, TrialJobId, ProvenanceJson FROM ReviewReports WHERE ProvenanceJson IS NOT NULL;");
            foreach (var (sql, mayBeGzip) in new[]
            {
                ("SELECT ProposalJson FROM ProposalRevisions;", true),
                ("SELECT DraftJson FROM Proposals WHERE DraftJson IS NOT NULL;", false),
                ("SELECT AnchorJson FROM Proposals WHERE AnchorJson IS NOT NULL;", false),
                ("SELECT ReceiptJson FROM Receipts;", false),
            })
                _proposalRecord.UnionWith(ReadJsonReferences(connection, transaction, sql, _all, mayBeGzip));
            var holdingFrom = $"""
                FROM Jobs j WHERE j.Kind = 'trial'
                    AND (j.Status IN {ActiveJobStatuses} OR NOT EXISTS (
                    SELECT 1 FROM Proposals p WHERE p.Status IN {ClosedStatuses} AND p.ProposalId = j.TrialProposalId))
                """;
            ReadKeyedJobRefs(_jobRefs, isTrial: true,
                $"SELECT j.JobId, {JobRepository.InputJsonOf("j.JobId")} {holdingFrom};");
            ReadKeyedJobRefs(_jobRefs, isTrial: true,
                $"SELECT j.JobId, j.ResultJson {holdingFrom} AND j.ResultJson IS NOT NULL;");
            ReadKeyedJobRefs(_jobRefs, isTrial: false,
                $"SELECT JobId, InputJson FROM Jobs JOIN JobPayloads USING (JobId) WHERE Kind = 'parsimony-report' AND Status IN {ActiveJobStatuses};");
        }

        private void ReadKeyedReviewReportRefs(List<(string ReportId, string TrialJobId, HashSet<string> Refs)> target, string sql)
        {
            var matcher = new ReferenceMatcher(_all);
            using var command = Command(connection, transaction, sql);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(2)) continue;
                var refs = ScanColumnReferences(reader, 2, matcher);
                if (refs.Count > 0) target.Add((reader.GetString(0), reader.GetString(1), refs));
            }
        }

        private void ReadKeyedJobRefs(List<(string JobId, bool IsTrial, HashSet<string> Refs)> target, bool isTrial, string sql)
        {
            var matcher = new ReferenceMatcher(_all);
            using var command = Command(connection, transaction, sql);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(1)) continue;
                var refs = ScanColumnReferences(reader, 1, matcher);
                if (refs.Count > 0) target.Add((reader.GetString(0), isTrial, refs));
            }
        }

        private void EnsureLineageLoaded()
        {
            if (_lineageLoaded) return;
            _lineageLoaded = true;
            _replacements = ReadPairs(connection, transaction,
                "SELECT AssessmentId, ReplacesAssessmentId FROM Assessments WHERE ReplacesAssessmentId IS NOT NULL;");
            _bases = ReadPairs(connection, transaction,
                "SELECT AssessmentId, BaseAssessmentId FROM Assessments WHERE BaseAssessmentId IS NOT NULL;");
            foreach (var (invocation, member) in ReadPairs(connection, transaction,
                         "SELECT InvocationId, AssessmentId FROM RetainedInvocationMembers;"))
            {
                if (!_invocationMembers.TryGetValue(invocation, out var list))
                    _invocationMembers[invocation] = list = [];
                list.Add(member);
            }
            var matcher = new ReferenceMatcher(_all);
            using (var command = Command(connection, transaction,
                       "SELECT InvocationId, SelectionDescriptorJson FROM RetainedInvocations;"))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    _invocationReferences.Add(reader.GetString(0), ScanColumnReferences(reader, 1, matcher));
            using (var command = Command(connection, transaction, "SELECT AssessmentId, ScopeJson FROM Assessments;"))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var refs = ScanColumnReferences(reader, 1, matcher);
                    if (refs.Count > 0) _assessmentReferences.Add(reader.GetString(0), refs);
                }
        }
    }

    private sealed class ReferenceMatcher
    {
        public readonly HashSet<string> Ids;
        public readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Lookup;
        public readonly int MinLength;
        public readonly int MaxLength;

        public ReferenceMatcher(HashSet<string> ids)
        {
            Ids = ids;
            Lookup = ids.GetAlternateLookup<ReadOnlySpan<char>>();
            var min = int.MaxValue;
            var max = 0;
            foreach (var id in ids)
            {
                var byteLen = Encoding.UTF8.GetByteCount(id);
                if (byteLen < min) min = byteLen;
                if (byteLen > max) max = byteLen;
            }
            MinLength = min;
            MaxLength = max;
        }
    }

    private static HashSet<string> ReadJsonReferences(SqliteConnection connection, SqliteTransaction transaction,
        string sql, HashSet<string> assessmentIds, bool mayBeGzip = false)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        if (assessmentIds.Count == 0) return references;
        var matcher = new ReferenceMatcher(assessmentIds);
        using var command = Command(connection, transaction, sql);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            ScanColumnReferences(reader, 0, matcher, references, mayBeGzip);
        }
        return references;
    }

    private static HashSet<string> ScanColumnReferences(SqliteDataReader reader, int ordinal, ReferenceMatcher matcher)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        ScanColumnReferences(reader, ordinal, matcher, references);
        return references;
    }

    private static void ScanColumnReferences(SqliteDataReader reader, int ordinal, ReferenceMatcher matcher,
        HashSet<string> references, bool mayBeGzip = false)
    {
        try
        {
            var fieldType = reader.GetFieldType(ordinal);
            if (fieldType == typeof(string) || fieldType == typeof(byte[]))
            {
                using var raw = reader.GetStream(ordinal);
                using var stream = mayBeGzip ? ProposalRevisionStorage.OpenDecodeStream(raw) : raw;
                ScanJsonStream(stream, matcher, references);
                return;
            }
            var text = Convert.ToString(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            ScanJsonBytes(Encoding.UTF8.GetBytes(text), matcher, references);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Stored evidence has malformed JSON; its Assessment citations are unknown.", exception);
        }
    }

    private static void ScanJsonStream(Stream stream, ReferenceMatcher matcher, HashSet<string> references)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        var charBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(Math.Max(64, matcher.MaxLength));
        try
        {
            var state = new JsonReaderState();
            var bytesInBuffer = 0;
            var isFinalBlock = false;
            var sawToken = false;
            while (true)
            {
                if (!isFinalBlock)
                {
                    if (bytesInBuffer == buffer.Length)
                    {
                        var grown = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                        buffer.AsSpan(0, bytesInBuffer).CopyTo(grown);
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                        buffer = grown;
                    }
                    var read = stream.Read(buffer, bytesInBuffer, buffer.Length - bytesInBuffer);
                    if (read == 0) isFinalBlock = true;
                    else bytesInBuffer += read;
                }
                var reader = new Utf8JsonReader(buffer.AsSpan(0, bytesInBuffer), isFinalBlock, state);
                while (reader.Read())
                {
                    sawToken = true;
                    if (reader.TokenType == JsonTokenType.String)
                        InspectStringToken(ref reader, matcher, references, ref charBuffer);
                }
                state = reader.CurrentState;
                var consumed = (int)reader.BytesConsumed;
                if (isFinalBlock)
                {
                    if (!sawToken) throw new JsonException("The JSON document is empty.");
                    break;
                }
                var leftover = bytesInBuffer - consumed;
                if (leftover > 0 && consumed > 0)
                    buffer.AsSpan(consumed, leftover).CopyTo(buffer);
                bytesInBuffer = leftover;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            System.Buffers.ArrayPool<char>.Shared.Return(charBuffer);
        }
    }

    private static void ScanJsonBytes(ReadOnlySpan<byte> utf8, ReferenceMatcher matcher, HashSet<string> references)
    {
        var charBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(Math.Max(64, matcher.MaxLength));
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            var sawToken = false;
            while (reader.Read())
            {
                sawToken = true;
                if (reader.TokenType == JsonTokenType.String)
                    InspectStringToken(ref reader, matcher, references, ref charBuffer);
            }
            if (!sawToken) throw new JsonException("The JSON document is empty.");
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(charBuffer);
        }
    }

    private static void InspectStringToken(ref Utf8JsonReader reader, ReferenceMatcher matcher,
        HashSet<string> references, ref char[] charBuffer)
    {
        var span = reader.ValueSpan;
        if (span.Length == 0) return;
        if (!reader.ValueIsEscaped)
        {
            if (span.Length > 1 && span[0] is (byte)'{' or (byte)'[')
            {
                try { ScanJsonBytes(span, matcher, references); }
                catch (JsonException) { }
                return;
            }
            if (span.Length < matcher.MinLength || span.Length > matcher.MaxLength) return;
            var charCount = Encoding.UTF8.GetCharCount(span);
            if (charCount > charBuffer.Length)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(charBuffer);
                charBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(charCount);
            }
            var written = Encoding.UTF8.GetChars(span, charBuffer);
            if (matcher.Lookup.TryGetValue(charBuffer.AsSpan(0, written), out var matched))
                references.Add(matched);
            return;
        }
        var text = reader.GetString()!;
        if (matcher.Ids.Contains(text)) references.Add(text);
        else if (text.Length > 1 && text[0] is '{' or '[')
        {
            try { ScanJsonBytes(Encoding.UTF8.GetBytes(text), matcher, references); }
            catch (JsonException) { }
        }
    }

    private static HashSet<string> References(string json, HashSet<string> assessmentIds)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        if (assessmentIds.Count == 0)
        {
            try { using var doc = JsonDocument.Parse(json); }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Stored evidence has malformed JSON; its Assessment citations are unknown.", exception);
            }
            return references;
        }
        try
        {
            ScanJsonBytes(Encoding.UTF8.GetBytes(json), new ReferenceMatcher(assessmentIds), references);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Stored evidence has malformed JSON; its Assessment citations are unknown.", exception);
        }
        return references;
    }

    /// <summary>Removes whole Assessments one by one, stopping between them on cancellation.</summary>
    private static HashSet<string> DeleteAssessments(SqliteConnection connection, SqliteTransaction transaction,
        HashSet<string> removable, bool removeInvocations, CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        Execute(connection, transaction, "CREATE TEMP TABLE IF NOT EXISTS RemovedAssessments (AssessmentId TEXT PRIMARY KEY);");
        Execute(connection, transaction, "DELETE FROM temp.RemovedAssessments;");
        if (removeInvocations)
        {
            Execute(connection, transaction, "CREATE TEMP TABLE IF NOT EXISTS RemovedInvocations (InvocationId TEXT PRIMARY KEY);");
            Execute(connection, transaction, "DELETE FROM temp.RemovedInvocations;");
        }
        var number = 0;
        foreach (var id in OrderTipsFirst(connection, transaction, removable))
        {
            if (cancellationToken.IsCancellationRequested) break;
            Execute(connection, transaction, "INSERT INTO temp.RemovedAssessments (AssessmentId) VALUES ($id);", ("$id", id));
            if (removeInvocations)
            {
                Execute(connection, transaction, "INSERT OR IGNORE INTO temp.RemovedInvocations SELECT InvocationId FROM RetainedInvocationMembers WHERE AssessmentId IN (SELECT AssessmentId FROM temp.RemovedAssessments);");
                Execute(connection, transaction, "DELETE FROM RetainedInvocationMembers WHERE AssessmentId IN (SELECT AssessmentId FROM temp.RemovedAssessments);");
                Execute(connection, transaction, "DELETE FROM RetainedInvocations WHERE InvocationId IN (SELECT InvocationId FROM temp.RemovedInvocations) AND NOT EXISTS (SELECT 1 FROM RetainedInvocationMembers m WHERE m.InvocationId = RetainedInvocations.InvocationId);");
            }
            foreach (var sql in new[]
            {
                "DELETE FROM PhonologyAssessmentDependencies WHERE AssessmentId IN (SELECT AssessmentId FROM temp.RemovedAssessments);",
                "DELETE FROM PhonologyAssessmentRows WHERE AssessmentId IN (SELECT AssessmentId FROM temp.RemovedAssessments);",
                "DELETE FROM PhonologyAssessmentBindings WHERE AssessmentId IN (SELECT AssessmentId FROM temp.RemovedAssessments);",
                "DELETE FROM Assessments WHERE AssessmentId IN (SELECT AssessmentId FROM temp.RemovedAssessments);",
                "DELETE FROM temp.RemovedAssessments;",
            })
                Execute(connection, transaction, sql);
            deleted.Add(id);
            progress?.Invoke($"Removed Assessment {id} ({++number} of {removable.Count}).");
        }
        // A removed Assessment's words go with it, even when the sweep stops early.
        WordLayers.DeleteUnused(connection, transaction);
        // Payloads are shared; a stopped sweep leaves orphans for the next one.
        if (!cancellationToken.IsCancellationRequested)
            RemoveUnusedPayloads(connection, transaction);
        if (removeInvocations)
            Execute(connection, transaction, "DELETE FROM AssessmentInvocations WHERE NOT EXISTS (SELECT 1 FROM Assessments a WHERE a.InvocationId = AssessmentInvocations.InvocationId) AND NOT EXISTS (SELECT 1 FROM RetainedInvocations r WHERE r.ArtifactInvocationId = AssessmentInvocations.InvocationId);");
        return deleted;
    }

    private static IReadOnlyList<string> OrderTipsFirst(
        SqliteConnection connection, SqliteTransaction transaction, HashSet<string> removable)
    {
        if (removable.Count <= 1) return removable.ToArray();
        var baseOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var childCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in removable) childCount[id] = 0;
        foreach (var (delta, root) in ReadPairs(connection, transaction,
            "SELECT AssessmentId, BaseAssessmentId FROM Assessments WHERE BaseAssessmentId IS NOT NULL;"))
        {
            if (!removable.Contains(delta) || !removable.Contains(root)) continue;
            baseOf[delta] = root;
            childCount[root]++;
        }
        var queue = new Queue<string>(removable.Where(id => childCount[id] == 0).Order(StringComparer.Ordinal));
        var ordered = new List<string>(removable.Count);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!emitted.Add(id)) continue;
            ordered.Add(id);
            if (baseOf.TryGetValue(id, out var parent) && --childCount[parent] == 0) queue.Enqueue(parent);
        }
        foreach (var id in removable.Order(StringComparer.Ordinal))
            if (emitted.Add(id)) ordered.Add(id);
        return ordered;
    }

    internal static void RemoveUnusedPayloads(SqliteConnection connection, SqliteTransaction transaction) =>
            Execute(connection, transaction, $"""
                DELETE FROM AssessmentWordPayloads WHERE Hash NOT IN (
                    SELECT SelectionWordsPayload FROM Assessments WHERE SelectionWordsPayload IS NOT NULL
                    UNION SELECT ScopePayload FROM Assessments WHERE ScopePayload IS NOT NULL
                    UNION SELECT SelectionDescriptorPayload FROM RetainedInvocations WHERE SelectionDescriptorPayload IS NOT NULL
                    UNION SELECT ScopePayload FROM RetainedInvocations WHERE ScopePayload IS NOT NULL
                    UNION SELECT PayloadHash FROM ReviewReportEvents WHERE PayloadHash IS NOT NULL
                    UNION {CoverageStateStore.HeldHashes});
                """);

    private static HashSet<string> ReadFrozenReportAssessmentIds(SqliteConnection connection,
        SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction,
            "SELECT ReportId, Kind, AssessmentId, ReportJson, EvidenceJson FROM Reports;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var reportId = reader.GetString(0);
            var kind = reader.IsDBNull(1) ? null : reader.GetString(1);
            var assessmentId = reader.IsDBNull(2) ? null : reader.GetString(2);
            switch (kind)
            {
                case "parsimony":
                    try
                    {
                        ids.UnionWith(ReadParsimonyReportAssessmentIds(reportId, reader.GetString(3),
                            reader.IsDBNull(4) ? null : reader.GetString(4)));
                    }
                    catch (Exception exception) when (exception is JsonException or ArgumentException or
                                                       InvalidOperationException)
                    {
                        throw new InvalidDataException(
                            $"Parsimony Report '{reportId}' has an unsupported or malformed Assessment citation.",
                            exception);
                    }
                    break;
                case CoverageReportProducer.KindName:
                case CorrectnessReportProducer.KindName:
                    if (assessmentId is null)
                        throw new InvalidDataException(
                            $"Report '{reportId}' has no direct Assessment citation for kind '{kind}'.");
                    break;
                case RejectedBeforeRuns.Kind:
                    break;
                case null:
                    if (assessmentId is null && (!reader.IsDBNull(3) || !reader.IsDBNull(4)))
                        throw new InvalidDataException(
                            $"Legacy Report '{reportId}' has stored evidence without a recognized Assessment citation.");
                    break;
                default:
                    throw new InvalidDataException(
                        $"Report '{reportId}' has unrecognized kind '{kind}' and its Assessment citations are unknown.");
            }
        }
        return ids;
    }

    private static HashSet<string> ReadParsimonyReportAssessmentIds(string reportId, string reportJson,
        string? evidenceJson)
    {
        using var document = JsonDocument.Parse(reportJson);
        RequireKnownObjectProperties(document.RootElement, "Parsimony Report",
        [
            "reportId", "inputs", "findings", "text", "assessmentIds", "measureRuns", "joinQuality",
            "dispositionProjection", "notes",
        ]);
        if (!document.RootElement.TryGetProperty("inputs", out _))
            throw new JsonException("A Parsimony Report must include its frozen inputs.");
        // Read citations without rejecting legacy evidenceRefs on findings saved before EvidenceObjects.
        var report = JsonSerializer.Deserialize<ParsimonyReportCitations>(reportJson, ParsimonyJsonOptions) ??
            throw new JsonException("The Parsimony Report is empty.");
        if (report.Inputs is null) throw new JsonException("The Parsimony Report inputs are missing.");
        if (!string.Equals(report.ReportId, reportId, StringComparison.Ordinal))
            throw new JsonException("The Parsimony Report id does not match its stored row.");

        var ids = CitationIds(report.AssessmentIds, "Parsimony Report Assessment ids");
        ids.UnionWith(CitationIds(report.Inputs.AssessmentIds, "Parsimony input Assessment ids"));
        if (evidenceJson is null) throw new JsonException("Frozen Parsimony evidence is missing.");
        using var evidenceDocument = JsonDocument.Parse(evidenceJson);
        RequireKnownObjectProperties(evidenceDocument.RootElement, "frozen Parsimony evidence",
            ["inputs", "grammarFactsPath", "evidencePath", "findings", "joinQuality"]);
        var evidence = JsonSerializer.Deserialize<FrozenParsimonyEvidence>(evidenceJson, ParsimonyJsonOptions) ??
            throw new JsonException("Frozen Parsimony evidence is empty.");
        if (evidence.Inputs is null || string.IsNullOrWhiteSpace(evidence.GrammarFactsPath) ||
            string.IsNullOrWhiteSpace(evidence.EvidencePath) || evidence.Findings is null ||
            evidence.Findings.Any(finding => finding is null || string.IsNullOrWhiteSpace(finding.FindingId) ||
                string.IsNullOrWhiteSpace(finding.EvidenceDigest)))
            throw new JsonException("Frozen Parsimony evidence is incomplete.");
        ids.UnionWith(CitationIds(evidence.Inputs.AssessmentIds, "frozen Parsimony input Assessment ids"));
        return ids;
    }

    // Strict mirror of ParsimonyReportResponse allowing only legacy evidenceRefs on pre-change findings.
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ParsimonyReportCitations(
        [property: JsonRequired] string ReportId,
        [property: JsonRequired] ParsimonyReportInputs Inputs,
        [property: JsonRequired] IReadOnlyList<ParsimonyFindingCitation> Findings,
        [property: JsonRequired] string Text)
    {
        public IReadOnlyList<string> AssessmentIds { get; init; } = [];
        public IReadOnlyList<ParsimonyMeasureRun> MeasureRuns { get; init; } = [];
        public ParsimonyJoinQuality? JoinQuality { get; init; }
        public ParsimonyDispositionProjectionCitation? DispositionProjection { get; init; }
        public required IReadOnlyList<ParsimonyNote> Notes { get; init; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ParsimonyDispositionProjectionCitation(
        string BundleId,
        string? ReportId,
        string? BaselineBundleDigest,
        string SourceProjectId,
        string JudgmentProjectionDigest,
        int ActiveCount,
        int SuppressedCount,
        int ResurfacedCount,
        int UnresolvedJudgmentCount,
        IReadOnlyList<ParsimonyFindingDispositionRowCitation> Findings,
        IReadOnlyList<ParsimonySuppressionHistoryViewRow> History,
        IReadOnlyList<ParsimonyUnresolvedJudgmentViewRow> Unresolved,
        int AgentSuppressedCount = 0);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ParsimonyFindingDispositionRowCitation(
        string? ReportId,
        string BaselineBundleId,
        string State,
        ParsimonyFindingCitation Finding,
        string? Disposition,
        string? Reason,
        string? Question,
        string? JudgmentId,
        string? RevisionId,
        string? PreviousEvidenceDigest,
        string? JudgmentState = null,
        string? Issue = null,
        IReadOnlyList<ParsimonyDispositionHeadView>? CurrentHeads = null,
        string? ActorKind = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ParsimonyFindingCitation(
        string FindingId,
        string MeasureId,
        ParsimonyAxis Axis,
        ParsimonyTier Tier,
        ParsimonyFindingAttachment AttachesTo,
        string? GroupKey,
        ParsimonyMeasureNumber Number,
        ParsimonyMeasureThreshold Threshold,
        string EvidenceDigest,
        string RecipeLink,
        IReadOnlyList<string> Limitations,
        ParsimonyVerification Verification,
        IReadOnlyList<ParsimonyEvidenceObject>? EvidenceObjects = null,
        IReadOnlyList<LegacyParsimonyEvidenceRef>? EvidenceRefs = null)
    {
        public IReadOnlyList<string> ItemNames { get; init; } = [];
        public string? Description { get; init; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record LegacyParsimonyEvidenceRef(string BundleId, string View, JsonElement Arguments);

    private static HashSet<string> CitationIds(IReadOnlyList<string>? candidates, string source)
    {
        if (candidates is null || candidates.Any(string.IsNullOrWhiteSpace))
            throw new JsonException($"{source} are missing or malformed.");
        return candidates.ToHashSet(StringComparer.Ordinal);
    }

    private static void RequireKnownObjectProperties(JsonElement element, string source,
        IReadOnlyCollection<string> expectedProperties)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException($"{source} must be a JSON object.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new JsonException($"{source} repeats '{property.Name}'.");
            if (!expectedProperties.Contains(property.Name))
                throw new JsonException($"{source} has unknown property '{property.Name}'.");
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record FrozenParsimonyEvidence(
        [property: JsonRequired] ParsimonyReportInputs Inputs,
        [property: JsonRequired] string GrammarFactsPath,
        [property: JsonRequired] string EvidencePath,
        [property: JsonRequired] IReadOnlyList<FrozenParsimonyFinding> Findings,
        [property: JsonRequired] ParsimonyJoinQuality? JoinQuality);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record FrozenParsimonyFinding(
        [property: JsonRequired] string FindingId,
        [property: JsonRequired] string EvidenceDigest);

    private static HashSet<string> ReadIds(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, string? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    private static List<(string Replacement, string Root)> ReadPairs(SqliteConnection connection,
        SqliteTransaction transaction, string sql)
    {
        using var command = Command(connection, transaction, sql);
        using var reader = command.ExecuteReader();
        var pairs = new List<(string, string)>();
        while (reader.Read()) pairs.Add((reader.GetString(0), reader.GetString(1)));
        return pairs;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, string? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, string? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);
        return command;
    }
}
