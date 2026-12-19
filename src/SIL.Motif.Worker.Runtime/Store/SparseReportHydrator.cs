using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using ReviewWordRow = SIL.Motif.Contract.Review.WordRow;

namespace SIL.Motif.Worker.Store;

/// <summary>Hydrates omitted unchanged ordinary cases for sparse delta-indexed review reports on read.</summary>
internal static class SparseReportHydrator
{
    internal sealed record DeltaHeader(
        bool IsDeltaIndexed,
        string TrialJobId,
        ReviewReportProvenance? Provenance,
        ReportView Summary);

    internal static DeltaHeader ReadHeader(
        SqliteConnection connection, SqliteTransaction transaction, string reportId, string summaryJson)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT IsDeltaIndexed, TrialJobId, ProvenanceJson FROM ReviewReports WHERE ReportId = $id;";
        command.Parameters.AddWithValue("$id", reportId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("The review report header is missing.");
        var isDelta = reader.GetInt64(0) != 0;
        var trialJobId = reader.GetString(1);
        var provenance = reader.IsDBNull(2) ? null
            : JsonSerializer.Deserialize<ReviewReportProvenance>(reader.GetString(2), ReviewJson.Options);
        var summary = JsonSerializer.Deserialize<ReportView>(summaryJson, ReviewJson.Options)
            ?? throw new InvalidDataException("Invalid review summary.");
        return new DeltaHeader(isDelta, trialJobId, provenance, summary);
    }

    internal static FrozenReviewInputs? LoadInputs(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction, string trialJobId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT InputJson FROM JobPayloads WHERE JobId = $job;";
        command.Parameters.AddWithValue("$job", trialJobId);
        if (command.ExecuteScalar() is not string inputJson) return null;
        var input = TrialJobInput.Parse(inputJson);
        if (input.ReviewInputs is not { } reference) return null;
        return ReviewInputArtifacts.Read(database, reference).Inputs;
    }

    internal static IReadOnlyList<string> FindMatchingCaseKeys(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        string trialJobId, string? word, string? caseKey, HashSet<string> existing)
    {
        if (LoadInputs(database, connection, transaction, trialJobId) is not { } inputs) return [];
        string? normalizedWord = word?.Normalize(NormalizationForm.FormD);
        var extra = new List<string>();
        foreach (var item in inputs.Cases)
        {
            if (existing.Contains(item.CaseKey)) continue;
            if (caseKey is not null)
            {
                if (string.Equals(item.CaseKey, caseKey, StringComparison.Ordinal)) extra.Add(item.CaseKey);
            }
            else if (string.Equals(item.Word.Normalize(NormalizationForm.FormD), normalizedWord, StringComparison.Ordinal))
            {
                extra.Add(item.CaseKey);
            }
        }
        return extra;
    }

    internal static ReviewWordRow? TryBuildOmittedWordRow(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        DeltaHeader header, string project, ReviewReportId report, string caseKey)
    {
        if (LoadInputs(database, connection, transaction, header.TrialJobId) is not { } inputs) return null;
        var planned = inputs.Cases.FirstOrDefault(c => string.Equals(c.CaseKey, caseKey, StringComparison.Ordinal));
        if (planned is null) return null;
        var evidence = LoadEvidenceForWords(database, header, new HashSet<string>(StringComparer.Ordinal) { planned.Word },
            new HashSet<string>(StringComparer.Ordinal) { planned.CaseKey });
        evidence.Before.TryGetValue(planned.Word, out var bWord);
        evidence.After.TryGetValue(planned.Word, out var aWord);
        evidence.BeforeObs.TryGetValue(planned.CaseKey, out var bObs);
        evidence.AfterObs.TryGetValue(planned.CaseKey, out var aObs);
        return BuildWordRow(project, report, planned, bWord, aWord, bObs, aObs);
    }

    internal static IReadOnlyList<ReadingRow>? TryBuildReadingRows(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        DeltaHeader header, string caseKey, Side? sideFilter)
    {
        if (LoadInputs(database, connection, transaction, header.TrialJobId) is not { } inputs) return null;
        var planned = inputs.Cases.FirstOrDefault(c => string.Equals(c.CaseKey, caseKey, StringComparison.Ordinal));
        if (planned is null) return null;
        var evidence = LoadEvidenceForWords(database, header, new HashSet<string>(StringComparer.Ordinal) { planned.Word },
            new HashSet<string>(StringComparer.Ordinal) { planned.CaseKey });
        evidence.Before.TryGetValue(planned.Word, out var bWord);
        evidence.After.TryGetValue(planned.Word, out var aWord);
        evidence.BeforeObs.TryGetValue(planned.CaseKey, out var bObs);
        evidence.AfterObs.TryGetValue(planned.CaseKey, out var aObs);
        bObs ??= ToObservation(planned.CaseKey, bWord);
        aObs ??= ToObservation(planned.CaseKey, aWord);
        if (bObs?.Morphology is null && aObs?.Morphology is null) return [];
        var rows = new List<ReadingRow>();
        if (sideFilter is null or Side.Before)
            rows.AddRange(TrialReviewPublisher.Readings(planned.Assertions, bObs, Side.Before));
        if (sideFilter is null or Side.After)
            rows.AddRange(TrialReviewPublisher.Readings(planned.Assertions, aObs, Side.After));
        return rows;
    }

    internal sealed record EvidenceBatch(
        Dictionary<string, AssessedWord> Before,
        Dictionary<string, AssessedWord> After,
        Dictionary<string, TrialReviewObservation> BeforeObs,
        Dictionary<string, TrialReviewObservation> AfterObs);

    internal static EvidenceBatch LoadEvidenceForWords(
        MotifDatabase database, DeltaHeader header, IReadOnlySet<string> words, IReadOnlySet<string> caseKeys)
    {
        var before = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        var after = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        var beforeObs = new Dictionary<string, TrialReviewObservation>(StringComparer.Ordinal);
        var afterObs = new Dictionary<string, TrialReviewObservation>(StringComparer.Ordinal);
        if (words.Count == 0 && caseKeys.Count == 0) return new(before, after, beforeObs, afterObs);

        if (header.Provenance is { } prov && (prov.BeforeAssessmentIds.Count > 0 || prov.AfterAssessmentIds.Count > 0))
        {
            var repo = new AssessmentRepository(database);
            LoadAssessmentWords(repo, prov.BeforeAssessmentIds, words, before);
            LoadAssessmentWords(repo, prov.AfterAssessmentIds, words, after);
        }

        if (before.Count == 0 && after.Count == 0 &&
            TrialReviewEvidence.ReadJob(database, header.TrialJobId) is { } ledger)
        {
            foreach (var item in ledger.Before)
                if (caseKeys.Contains(item.CaseKey)) beforeObs[item.CaseKey] = item;
            foreach (var item in ledger.After)
                if (caseKeys.Contains(item.CaseKey)) afterObs[item.CaseKey] = item;
        }
        return new(before, after, beforeObs, afterObs);
    }

    private static void LoadAssessmentWords(
        AssessmentRepository repo, IReadOnlyList<string> ids, IReadOnlySet<string> words, Dictionary<string, AssessedWord> target)
    {
        foreach (var id in ids)
        {
            try
            {
                foreach (var w in repo.ReadWords(id, words)) target[w.Word] = w;
            }
            catch (KeyNotFoundException) { }
            catch (AssessmentExpiredException) { }
        }
    }

    internal static Dictionary<string, bool> LoadParsedMap(
        MotifDatabase database, DeltaHeader header)
    {
        if (header.Provenance?.AfterAssessmentIds is { Count: > 0 } ids &&
            new AssessmentRepository(database).ReadWordParsedMap(ids) is { } map)
            return map;
        var fallback = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (TrialReviewEvidence.ReadJob(database, header.TrialJobId) is { } ledger)
        {
            foreach (var obs in ledger.After)
                fallback[obs.Word] = obs.Morphology is { InvalidShape: false, Refusal: null, Analyses.Count: > 0 } ||
                    string.Equals(obs.Outcome, "analysed", StringComparison.OrdinalIgnoreCase);
        }
        return fallback;
    }

    internal static TrialReviewObservation? ToObservation(string caseKey, AssessedWord? word) =>
        word is null ? null : new TrialReviewObservation(caseKey, word.Word, word.Outcome, word.Morphology);

    internal static ReviewWordRow BuildWordRow(
        string project, ReviewReportId report, ReviewPlannedCase planned,
        AssessedWord? beforeWord, AssessedWord? afterWord,
        TrialReviewObservation? beforeObs, TrialReviewObservation? afterObs)
    {
        beforeObs ??= ToObservation(planned.CaseKey, beforeWord);
        afterObs ??= ToObservation(planned.CaseKey, afterWord);
        var beforeReadings = ReadingCount(beforeObs, beforeWord);
        var afterReadings = ReadingCount(afterObs, afterWord);
        var hasReadings = beforeObs?.Morphology is not null || afterObs?.Morphology is not null;
        var link = hasReadings ? new ReadTarget(TargetKind.Resource, "readings",
            $"motif://projects/{Uri.EscapeDataString(project)}/trial-reports/{Uri.EscapeDataString(report.Value)}/cases/{Uri.EscapeDataString(planned.CaseKey)}/readings",
            null, null) : null;
        var beforeSide = new WordSide(Completion.Complete, [], beforeReadings, 0, 0, 0, 0, 0, 0, null, link);
        var afterSide = new WordSide(Completion.Complete, [], afterReadings, 0, 0, 0, 0, 0, 0, null, link);
        return new ReviewWordRow(planned.CaseKey, planned.WordKey, planned.Word, planned.WritingSystemId,
            beforeSide, afterSide, [], [], [], 0, 0,
            new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed,
            link is null ? [] : [link]);
    }

    private static long? ReadingCount(TrialReviewObservation? obs, AssessedWord? word)
    {
        if (obs?.Morphology is { InvalidShape: false, Refusal: null, Analyses: { } analyses })
            return analyses.Count(ReviewCaseClassifier.Exact);
        if (word?.Morphology is { InvalidShape: false, Refusal: null, Analyses: { } wa })
            return wa.Count(ReviewCaseClassifier.Exact);
        return word is null && obs is null ? null : 0L;
    }

    internal static string NormalizeSortText(string text) =>
        text.IsNormalized(NormalizationForm.FormD) ? text : text.Normalize(NormalizationForm.FormD);

    internal static int CompareCaseKeys((string WordSort, string WsSort, string CaseKey) a,
        (string WordSort, string WsSort, string CaseKey) b)
    {
        var cmp = StringComparer.Ordinal.Compare(a.WordSort, b.WordSort);
        if (cmp != 0) return cmp;
        cmp = StringComparer.Ordinal.Compare(a.WsSort, b.WsSort);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey);
    }

    internal static bool CanUseOmittedWordPage(ReviewPageRequest request)
    {
        if (request.Section != "wordforms" || request.Set is not null || request.Flag is not null) return false;
        if (request.Filter is not (null or "unchanged" or "review")) return false;
        if (request.Outcome is null) return true;
        var tokens = request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Any(t => t is "parsed" or "no-parse");
    }

    internal static bool MatchesOmittedCase(ReviewPageRequest request, bool isParsed)
    {
        if (request.Filter == "review" && isParsed) return false;
        if (request.Outcome is null) return true;
        var tokens = request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Any(t => (t == "parsed" && isParsed) || (t == "no-parse" && !isParsed));
    }

    internal static bool NeedsParsedCheckForOmitted(ReviewPageRequest request) =>
        request.Filter == "review" || request.Outcome is not null;

    internal static IReadOnlyList<ReviewWordRow> BuildUnchangedWorkRows(
        MotifDatabase database, DeltaHeader header, FrozenReviewInputs inputs, HashSet<string> storedKeys)
    {
        if (header.Provenance is not { BeforeAssessmentIds.Count: > 0, AfterAssessmentIds.Count: > 0 } prov)
            return [];
        var workCases = inputs.Cases.Where(c => !storedKeys.Contains(c.CaseKey)).ToList();
        if (workCases.Count == 0) return [];
        var words = new HashSet<string>(workCases.Select(c => c.Word), StringComparer.Ordinal);
        var before = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        var after = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        var repo = new AssessmentRepository(database);
        LoadAssessmentWords(repo, prov.BeforeAssessmentIds, words, before);
        LoadAssessmentWords(repo, prov.AfterAssessmentIds, words, after);
        var requests = inputs.Cases.ToLookup(item => (item.WritingSystemId, item.Word));
        var rows = new List<ReviewWordRow>();
        foreach (var item in workCases)
        {
            if (!before.TryGetValue(item.Word, out var bw) || !after.TryGetValue(item.Word, out var aw)) continue;
            if (bw.IsIncomplete || aw.IsIncomplete || bw.ParserWork is not { } bp || aw.ParserWork is not { } ap || bp != ap)
                continue;
            var matching = requests[(item.WritingSystemId, item.Word)];
            var memberships = matching.SelectMany(candidate => candidate.Memberships).ToArray();
            var bCount = bw.Morphology?.Analyses.Count;
            var aCount = aw.Morphology?.Analyses.Count;
            rows.Add(new ReviewWordRow(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId,
                new WordSide(Completion.Complete, [], bCount, null, null, null, null, null, null, null, null),
                new WordSide(Completion.Complete, [], aCount, null, null, null, null, null, null, null, null),
                [], [], memberships.Select(m => m.SetId).Distinct(StringComparer.Ordinal).ToArray(),
                memberships.Length, matching.Sum(c => c.Assertions.Count),
                new WorkChange(0.0, 1, inputs.ScopeDigest, WorkComparison.Comparable, []), Attribution.NotAttributed,
                [new ReadTarget(TargetKind.Tool, "Word detail", null, "motif_proposal_trial",
                    new ReadArguments(ProposalId: inputs.ProposalId))]));
        }
        return rows;
    }
}
