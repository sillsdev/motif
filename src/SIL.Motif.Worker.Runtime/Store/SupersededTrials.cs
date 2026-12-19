using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Assess;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Finds the completed Trials a newer completed Trial of the same Proposal replaces (ADR 0023). A newer Trial replaces
/// an older one only when it covers at least the older one's Assessment kinds and words, so a later narrower Trial
/// never hides an Apply-ready Assessment; a Trial whose scope cannot be read is never replaced and never replaces.
/// </summary>
internal static class SupersededTrials
{
    internal sealed record Trial(string JobId, string ProposalId, string CreatedUtc,
        IReadOnlySet<string> AssessmentIds);

    private sealed record Candidate(string JobId, string ProposalId, string CreatedUtc, string[] AssessmentIds);

    private sealed record LoadedTrial(string JobId, string ProposalId, string CreatedUtc,
        IReadOnlySet<string> AssessmentIds, IReadOnlySet<string> Kinds, IReadOnlyList<HashSet<string>>? WordSets);

    private sealed record AssessmentScopeInfo(string Kind, HashSet<string>? Words, bool Invalid);

    /// <summary>The superseded completed Trials, each with the Assessments its result names.</summary>
    internal static IReadOnlyList<Trial> Find(SqliteConnection connection, SqliteTransaction transaction)
    {
        var byProposal = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT JobId, CreatedUtc,
                       CASE WHEN json_valid(InputJson) AND json_type(InputJson, '$.proposalJson') = 'text'
                                 AND json_valid(json_extract(InputJson, '$.proposalJson'))
                                 AND json_type(json_extract(InputJson, '$.proposalJson')) = 'object'
                                 AND json_type(json_extract(InputJson, '$.proposalJson'), '$.proposalId') = 'text'
                            THEN json_extract(json_extract(InputJson, '$.proposalJson'), '$.proposalId') END,
                       CASE WHEN json_valid(ResultJson) AND json_type(ResultJson) = 'object'
                                 AND json_type(ResultJson, '$.assessmentIds') = 'array'
                            THEN json_extract(ResultJson, '$.assessmentIds') END
                FROM Jobs JOIN JobPayloads USING (JobId)
                WHERE Kind = 'trial' AND Status = 'completed' AND ResultJson IS NOT NULL AND json_valid(ResultJson)
                  AND json_valid(InputJson) AND json_valid(json_extract(InputJson, '$.proposalJson'));
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(2) || reader.IsDBNull(3)) continue;
                var proposalId = reader.GetString(2);
                var ids = ReadAssessmentIds(reader.GetString(3));
                if (ids is null || ids.Length == 0) continue;
                if (!byProposal.TryGetValue(proposalId, out var list))
                    byProposal[proposalId] = list = [];
                list.Add(new Candidate(reader.GetString(0), proposalId, reader.GetString(1), ids));
            }
        }
        var superseded = new List<Trial>();
        foreach (var group in byProposal.Values)
        {
            if (group.Count < 2) continue;
            var neededIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in group)
                foreach (var id in candidate.AssessmentIds)
                    neededIds.Add(id);
            var assessments = LoadScopes(connection, transaction, neededIds);
            var loaded = new List<LoadedTrial>(group.Count);
            foreach (var candidate in group)
                if (TryBuildLoaded(candidate, assessments) is { } trial)
                    loaded.Add(trial);
            if (loaded.Count < 2) continue;
            loaded.Sort(static (left, right) =>
            {
                var created = StringComparer.Ordinal.Compare(left.CreatedUtc, right.CreatedUtc);
                return created != 0 ? created : StringComparer.Ordinal.Compare(left.JobId, right.JobId);
            });
            for (var index = 0; index < loaded.Count; index++)
            {
                var older = loaded[index];
                for (var newerIndex = index + 1; newerIndex < loaded.Count; newerIndex++)
                {
                    if (!Covers(loaded[newerIndex], older)) continue;
                    superseded.Add(new Trial(older.JobId, older.ProposalId, older.CreatedUtc, older.AssessmentIds));
                    break;
                }
            }
        }
        return superseded;
    }

    /// <summary>
    /// Finds completed Trial Jobs whose <c>ReviewReports</c> row has already released its detail and input references
    /// (<c>DetailAvailable = 0</c>, <c>InputReferencesJson = '[]'</c>), a strictly newer report exists for the same
    /// Proposal and a different Trial Job, and none of the Job's recorded <c>After</c> Assessments remain in
    /// <paramref name="existingAssessmentIds"/>. Used by retention holds so superseded Trials do not pin stale
    /// <c>beforeAssessmentIds</c> indefinitely after their <c>After</c> Assessments have been pruned.
    /// </summary>
    internal static HashSet<string> FindReleasedReportJobs(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlySet<string> existingAssessmentIds)
    {
        var released = new HashSet<string>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT r.TrialJobId, j.ResultJson
            FROM ReviewReports r
            JOIN Jobs j ON j.JobId = r.TrialJobId
            WHERE r.DetailAvailable = 0
              AND r.InputReferencesJson = '[]'
              AND j.Kind = 'trial'
              AND j.Status = 'completed'
              AND j.ResultJson IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1 FROM ReviewReports r3
                  WHERE r3.ProjectKey = r.ProjectKey
                    AND r3.ProposalId = r.ProposalId
                    AND r3.TrialJobId = r.TrialJobId
                    AND ({ReviewReportRepository.JudgedAtSql("r3")} > {ReviewReportRepository.JudgedAtSql("r")}
                         OR ({ReviewReportRepository.JudgedAtSql("r3")} = {ReviewReportRepository.JudgedAtSql("r")}
                             AND r3.ReportId > r.ReportId)))
              AND EXISTS (
                  SELECT 1 FROM ReviewReports r2
                  WHERE r2.ProjectKey = r.ProjectKey
                    AND r2.ProposalId = r.ProposalId
                    AND r2.TrialJobId != r.TrialJobId
                    AND ({ReviewReportRepository.JudgedAtSql("r2")} > {ReviewReportRepository.JudgedAtSql("r")}
                         OR ({ReviewReportRepository.JudgedAtSql("r2")} = {ReviewReportRepository.JudgedAtSql("r")}
                             AND r2.ReportId > r.ReportId)));
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var jobId = reader.GetString(0);
            var ids = ReadResultAssessmentIds(reader.GetString(1));
            if (ids is null || ids.Length == 0) continue;
            var anyAlive = false;
            foreach (var id in ids)
            {
                if (!existingAssessmentIds.Contains(id)) continue;
                anyAlive = true;
                break;
            }
            if (!anyAlive) released.Add(jobId);
        }
        return released;
    }

    private static string[]? ReadResultAssessmentIds(string resultJson)
    {
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("assessmentIds", out var property) ||
                property.ValueKind != JsonValueKind.Array)
                return null;
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in property.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } id) return null;
                unique.Add(id);
            }
            return [.. unique];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string[]? ReadAssessmentIds(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } id) return null;
                unique.Add(id);
            }
            return [.. unique];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, AssessmentScopeInfo> LoadScopes(SqliteConnection connection,
        SqliteTransaction transaction, HashSet<string> neededIds)
    {
        var result = new Dictionary<string, AssessmentScopeInfo>(neededIds.Count, StringComparer.Ordinal);
        if (neededIds.Count == 0) return result;
        var byPayloadHash = new Dictionary<string, (HashSet<string>? Words, bool Invalid)>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT a.AssessmentId, a.Kind, a.ScopeJson,
                   CASE WHEN a.ScopePayload IS NOT NULL THEN hex(a.ScopePayload) END,
                   (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = a.ScopePayload) AS ScopePayload
            FROM Assessments a
            WHERE a.AssessmentId IN (SELECT value FROM json_each($ids));
            """;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(neededIds));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var kind = reader.GetString(1);
            if (!reader.IsDBNull(3))
            {
                var hashHex = reader.GetString(3);
                if (!byPayloadHash.TryGetValue(hashHex, out var cached))
                {
                    if (reader.IsDBNull(4))
                    {
                        cached = (null, true);
                    }
                    else
                    {
                        cached = ParseScopeWords(Decompress((byte[])reader.GetValue(4)));
                    }
                    byPayloadHash[hashHex] = cached;
                }
                result[id] = new AssessmentScopeInfo(kind, cached.Words, cached.Invalid);
            }
            else
            {
                var parsed = ParseScopeWords(reader.GetString(2));
                result[id] = new AssessmentScopeInfo(kind, parsed.Words, parsed.Invalid);
            }
        }
        return result;
    }

    private static (HashSet<string>? Words, bool Invalid) ParseScopeWords(string scopeJson)
    {
        try
        {
            using var scope = JsonDocument.Parse(scopeJson);
            if (scope.RootElement.ValueKind != JsonValueKind.Object ||
                !scope.RootElement.TryGetProperty("words", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return (null, false);
            var words = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } word)
                    return (null, true);
                words.Add(word);
            }
            return (words, false);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or
            InvalidOperationException or NullReferenceException)
        {
            return (null, true);
        }
    }

    private static LoadedTrial? TryBuildLoaded(Candidate candidate,
        Dictionary<string, AssessmentScopeInfo> assessments)
    {
        var ids = candidate.AssessmentIds.ToHashSet(StringComparer.Ordinal);
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        List<HashSet<string>>? wordSets = [];
        foreach (var id in ids)
        {
            // A result naming an Assessment that is gone is not a complete Trial: it replaces nothing.
            if (!assessments.TryGetValue(id, out var info) || info.Invalid) return null;
            kinds.Add(info.Kind);
            if (wordSets is null) continue;
            if (info.Words is null) wordSets = null;
            else if (!wordSets.Contains(info.Words)) wordSets.Add(info.Words);
        }
        return new LoadedTrial(candidate.JobId, candidate.ProposalId, candidate.CreatedUtc, ids, kinds, wordSets);
    }

    private static bool Covers(LoadedTrial newer, LoadedTrial older)
    {
        if (newer.WordSets is not { } newerSets || older.WordSets is not { } olderSets) return false;
        if (!older.Kinds.IsSubsetOf(newer.Kinds)) return false;
        foreach (var olderSet in olderSets)
        {
            if (newerSets.Contains(olderSet)) continue;
            foreach (var word in olderSet)
            {
                var found = false;
                for (var index = 0; index < newerSets.Count; index++)
                {
                    if (!newerSets[index].Contains(word)) continue;
                    found = true;
                    break;
                }
                if (!found) return false;
            }
        }
        return true;
    }

    private static string Decompress(byte[] bytes)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var decompressed = new System.IO.Compression.BrotliStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var reader = new StreamReader(decompressed, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
