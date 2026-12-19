using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Parser;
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

    internal sealed record PartitionBindings(
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> Before,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> After,
        string? BeforePartialDigest = null,
        ReviewInputReference? InputReference = null);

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
        try { return ReviewInputArtifacts.Read(database, reference).Inputs; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    internal static PartitionBindings LoadPartitions(
        SqliteConnection connection, SqliteTransaction transaction, DeltaHeader header)
    {
        string? inputJson = null;
        string? resultJson = null;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT p.InputJson, j.ResultJson FROM Jobs j LEFT JOIN JobPayloads p USING (JobId) WHERE j.JobId = $job;";
            command.Parameters.AddWithValue("$job", header.TrialJobId);
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                inputJson = reader.IsDBNull(0) ? null : reader.GetString(0);
                resultJson = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>? before = null;
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>? after = null;
        string? beforePartialDigest = null;
        ReviewInputReference? inputReference = null;
        if (inputJson is not null)
        {
            try
            {
                var input = TrialJobInput.Parse(inputJson);
                beforePartialDigest = input.ReviewBeforePartial;
                inputReference = input.ReviewInputs;
                if (input.ReviewBaselines is { Count: > 0 } baselines)
                    before = baselines.Select(b => (b.WritingSystemId, b.AssessmentIds)).ToArray();
            }
            catch (Exception exception) when (exception is JsonException or SIL.Motif.Contract.Parsing.ContractParseException) { }
        }
        if (resultJson is not null && TrialJobHandler.TryParseCompletionReview(resultJson) is { ReviewAfter: { Count: > 0 } reviewAfter })
            after = reviewAfter.Select(a => (a.WritingSystemId, a.AssessmentIds)).ToArray();

        before ??= header.Provenance?.BeforeAssessmentIds is { Count: > 0 } bIds ? [(null, bIds)] : [];
        after ??= header.Provenance?.AfterAssessmentIds is { Count: > 0 } aIds ? [(null, aIds)] : [];
        return new PartitionBindings(before, after, beforePartialDigest, inputReference);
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
        var evidence = LoadEvidenceForWords(database, connection, transaction, header,
            new HashSet<string>(StringComparer.Ordinal) { planned.Word });
        evidence.TryGetBefore(planned.WritingSystemId, planned.Word, out var bWord);
        evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aWord);
        return BuildWordRow(project, report, planned, bWord, aWord);
    }

    internal static IReadOnlyList<ReadingRow>? TryBuildReadingRows(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        DeltaHeader header, string caseKey, Side? sideFilter)
    {
        if (LoadInputs(database, connection, transaction, header.TrialJobId) is not { } inputs) return null;
        var planned = inputs.Cases.FirstOrDefault(c => string.Equals(c.CaseKey, caseKey, StringComparison.Ordinal));
        if (planned is null) return null;
        var evidence = LoadEvidenceForWords(database, connection, transaction, header,
            new HashSet<string>(StringComparer.Ordinal) { planned.Word });
        var hasBefore = evidence.TryGetBefore(planned.WritingSystemId, planned.Word, out var bWord);
        var hasAfter = evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aWord);
        if (sideFilter is null or Side.Before && (!evidence.BeforeAvailable || !hasBefore)) return null;
        if (sideFilter is null or Side.After && (!evidence.AfterAvailable || !hasAfter)) return null;
        var bObs = ToObservation(planned.CaseKey, bWord);
        var aObs = ToObservation(planned.CaseKey, aWord);
        var rows = new List<ReadingRow>();
        if (sideFilter is null or Side.Before && bObs is not null)
            rows.AddRange(TrialReviewPublisher.Readings(planned.Assertions, bObs, Side.Before));
        if (sideFilter is null or Side.After && aObs is not null)
            rows.AddRange(TrialReviewPublisher.Readings(planned.Assertions, aObs, Side.After));
        return rows;
    }

    internal sealed record EvidenceBatch(
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> Before,
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> After,
        bool BeforeAvailable,
        bool AfterAvailable,
        bool BeforeHasUnpartitioned,
        bool AfterHasUnpartitioned)
    {
        internal bool TryGetBefore(string? writingSystemId, string word, out AssessedWord? value) =>
            Before.TryGetValue((writingSystemId, word), out value) ||
            (BeforeHasUnpartitioned && writingSystemId is not null && Before.TryGetValue((null, word), out value));

        internal bool TryGetAfter(string? writingSystemId, string word, out AssessedWord? value) =>
            After.TryGetValue((writingSystemId, word), out value) ||
            (AfterHasUnpartitioned && writingSystemId is not null && After.TryGetValue((null, word), out value));
    }

    internal static EvidenceBatch LoadEvidenceForWords(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        DeltaHeader header, IReadOnlySet<string> words)
    {
        var before = new Dictionary<(string? WritingSystemId, string Word), AssessedWord>();
        var after = new Dictionary<(string? WritingSystemId, string Word), AssessedWord>();
        if (words.Count == 0)
            return new(before, after, false, false, false, false);

        var partitions = LoadPartitions(connection, transaction, header);
        var repo = new AssessmentRepository(database);
        var beforeAvailable = partitions.Before.Count > 0 && LoadPartitionWords(repo, partitions.Before, words, before);
        var beforeHasUnpartitioned = partitions.Before.Any(p => p.WritingSystemId is null);
        if (partitions.BeforePartialDigest is { } partialDigest &&
            LoadPartialBefore(database, partialDigest, partitions.InputReference, words, before))
        {
            beforeAvailable = true;
            beforeHasUnpartitioned = true;
        }
        var afterAvailable = partitions.After.Count > 0 && LoadPartitionWords(repo, partitions.After, words, after);
        var afterHasUnpartitioned = partitions.After.Any(p => p.WritingSystemId is null);
        return new(before, after, beforeAvailable, afterAvailable, beforeHasUnpartitioned, afterHasUnpartitioned);
    }

    private static bool LoadPartialBefore(
        MotifDatabase database,
        string partialDigest,
        ReviewInputReference? inputReference,
        IReadOnlySet<string> words,
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> target)
    {
        IReadOnlyList<TrialReviewObservation> partial;
        try { partial = TrialReviewEvidence.ReadBefore(database, partialDigest); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException) { return false; }

        ReviewInputArtifact? artifact = null;
        if (inputReference is { } reference)
        {
            try { artifact = ReviewInputArtifacts.Read(database, reference); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException) { }
        }
        var caseWs = artifact?.Inputs.Cases.ToDictionary(c => c.CaseKey, c => c.WritingSystemId, StringComparer.Ordinal);
        var matched = new List<(string? Ws, AssessedWord Word)>();
        var needsFreeze = false;
        foreach (var obs in partial)
        {
            if (!words.Contains(obs.Word)) continue;
            var assessed = obs.Morphology is null
                ? new AssessedWord(obs.Word, obs.Outcome, [])
                : TrialReviewEvidence.PartialWord(obs.Morphology) with { Outcome = obs.Outcome };
            if (assessed.Morphology?.Analyses.Any(a => a.Morphs is { Count: > 0 } && a.MorphemeAcceptance is null) == true)
                needsFreeze = true;
            var ws = caseWs is not null && caseWs.TryGetValue(obs.CaseKey, out var foundWs) ? foundWs : null;
            matched.Add((ws, assessed));
        }
        if (needsFreeze)
        {
            var baselineFile = artifact?.BaselineFile;
            using var project = baselineFile is not null && File.Exists(baselineFile)
                ? SIL.Motif.Host.Baselines.BaselineReadCache.Open(baselineFile) : null;
            var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(project?.Cache);
            for (var i = 0; i < matched.Count; i++)
            {
                if (matched[i].Word.Morphology is { } morph && morph.Analyses.Any(a => a.MorphemeAcceptance is null))
                {
                    var frozen = morph with
                    {
                        Analyses = morph.Analyses.Select(a => a.MorphemeAcceptance is null ? reader.CaptureVerified(a) : a).ToArray(),
                    };
                    matched[i] = (matched[i].Ws, matched[i].Word with { Morphology = frozen });
                }
            }
        }
        foreach (var (ws, word) in matched) target.TryAdd((ws, word.Word), word);
        return true;
    }

    private static bool LoadPartitionWords(
        AssessmentRepository repo,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions,
        IReadOnlySet<string> words,
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> target)
    {
        var allLoaded = true;
        foreach (var (ws, ids) in partitions)
        {
            foreach (var id in ids)
            {
                try
                {
                    foreach (var w in repo.ReadWords(id, words))
                        target[(ws, w.Word)] = w;
                }
                catch (Exception exception) when (exception is KeyNotFoundException or AssessmentExpiredException or InvalidDataException)
                {
                    allLoaded = false;
                }
            }
        }
        return allLoaded;
    }

    internal static (Dictionary<(string? WritingSystemId, string Word), bool>? Map, bool HasUnpartitioned) LoadParsedMap(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction, DeltaHeader header)
    {
        var partitions = LoadPartitions(connection, transaction, header);
        if (partitions.After.Count == 0) return (null, false);
        var map = new AssessmentRepository(database).ReadWordParsedMapByPartition(partitions.After);
        return (map, partitions.After.Any(p => p.WritingSystemId is null));
    }

    internal static bool TryLookupParsed(
        Dictionary<(string? WritingSystemId, string Word), bool> parsedMap,
        bool hasUnpartitioned, string? writingSystemId, string word, out bool parsed) =>
        parsedMap.TryGetValue((writingSystemId, word), out parsed) ||
        (hasUnpartitioned && writingSystemId is not null && parsedMap.TryGetValue((null, word), out parsed));

    internal static TrialReviewObservation? ToObservation(string caseKey, AssessedWord? word) =>
        word is null ? null : new TrialReviewObservation(caseKey, word.Word, word.Outcome, word.Morphology);

    internal static ReviewWordRow BuildWordRow(
        string project, ReviewReportId report, ReviewPlannedCase planned,
        AssessedWord? beforeWord, AssessedWord? afterWord)
    {
        var beforeObs = ToObservation(planned.CaseKey, beforeWord);
        var afterObs = ToObservation(planned.CaseKey, afterWord);
        var beforeReadings = ReadingCount(beforeObs, beforeWord);
        var afterReadings = ReadingCount(afterObs, afterWord);
        var hasReadings = beforeObs?.Morphology is not null || afterObs?.Morphology is not null;
        var link = hasReadings ? new ReadTarget(TargetKind.Resource, "readings",
            $"motif://projects/{Uri.EscapeDataString(project)}/trial-reports/{Uri.EscapeDataString(report.Value)}/cases/{Uri.EscapeDataString(planned.CaseKey)}/readings",
            null, null) : null;
        var beforeSide = new WordSide(SideCompletion(beforeWord), [], beforeReadings, 0, 0, 0, 0, 0, 0, null, link);
        var afterSide = new WordSide(SideCompletion(afterWord), [], afterReadings, 0, 0, 0, 0, 0, 0, null, link);
        return new ReviewWordRow(planned.CaseKey, planned.WordKey, planned.Word, planned.WritingSystemId,
            beforeSide, afterSide, [], [], [], 0, 0,
            new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed,
            link is null ? [] : [link]);
    }

    private static Completion SideCompletion(AssessedWord? word) =>
        word is null ? Completion.NotMeasured : word.IsIncomplete ? Completion.Stopped : Completion.Complete;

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

    internal static (int TotalUnchanged, IReadOnlyList<ReviewWordRow> PageRows) BuildUnchangedWorkPage(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        DeltaHeader header, FrozenReviewInputs inputs, HashSet<string> storedKeys, int startIndex, int limit)
    {
        if (header.Provenance is not { BeforeAssessmentIds.Count: > 0, AfterAssessmentIds.Count: > 0 })
            return (0, []);

        var requests = inputs.Cases.ToLookup(item => (item.WritingSystemId, item.Word));
        var canonicalUnchanged = new List<ReviewPlannedCase>();
        foreach (var group in requests)
        {
            var canonical = group.OrderBy(item => item.CaseKey, StringComparer.Ordinal).First();
            if (!storedKeys.Contains(canonical.CaseKey))
                canonicalUnchanged.Add(canonical);
        }
        var total = canonicalUnchanged.Count;
        if (startIndex >= total || limit <= 0)
            return (total, []);

        var slice = canonicalUnchanged.Skip(startIndex).Take(limit).ToArray();
        var words = new HashSet<string>(slice.Select(c => c.Word), StringComparer.Ordinal);
        var evidence = LoadEvidenceForWords(database, connection, transaction, header, words);
        var rows = new List<ReviewWordRow>(slice.Length);
        foreach (var item in slice)
        {
            if (!evidence.TryGetBefore(item.WritingSystemId, item.Word, out var bw) || bw is null ||
                !evidence.TryGetAfter(item.WritingSystemId, item.Word, out var aw) || aw is null) continue;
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
        return (total, rows);
    }
}
