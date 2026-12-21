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

        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>? rawBefore = null;
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>? rawAfter = null;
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
                    rawBefore = baselines.Select(b => (b.WritingSystemId, (IReadOnlyList<string>)b.AssessmentIds)).ToArray();
            }
            catch (Exception exception) when (exception is JsonException or SIL.Motif.Contract.Parsing.ContractParseException) { }
        }
        if (resultJson is not null && TrialJobHandler.TryParseCompletionReview(resultJson) is { ReviewAfter: { Count: > 0 } reviewAfter })
            rawAfter = reviewAfter.Select(a => (a.WritingSystemId, (IReadOnlyList<string>)a.AssessmentIds)).ToArray();

        var (_, before) = TrialReviewEvidence.ResolvePartitions(rawBefore, static p => p.WritingSystemId, static p => p.AssessmentIds,
            header.Provenance?.BeforeAssessmentIds);
        var (_, after) = TrialReviewEvidence.ResolvePartitions(rawAfter, static p => p.WritingSystemId, static p => p.AssessmentIds,
            header.Provenance?.AfterAssessmentIds);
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
        DeltaHeader header, IReadOnlySet<string> words, PartitionBindings? preloadedPartitions = null)
    {
        var before = new Dictionary<(string? WritingSystemId, string Word), AssessedWord>();
        var after = new Dictionary<(string? WritingSystemId, string Word), AssessedWord>();
        if (words.Count == 0)
            return new(before, after, false, false, false, false);

        var partitions = preloadedPartitions ?? LoadPartitions(connection, transaction, header);
        var repo = new AssessmentRepository(database);
        var beforeAvailable = partitions.Before.Count > 0 && TrialReviewEvidence.LoadPartitionWords(repo, partitions.Before, _ => words, before, ignoreMissing: true);
        var beforeHasUnpartitioned = partitions.Before.Any(p => p.WritingSystemId is null);
        if (partitions.BeforePartialDigest is { } partialDigest &&
            LoadPartialBefore(database, partialDigest, partitions.InputReference, words, before))
        {
            beforeAvailable = true;
            beforeHasUnpartitioned = true;
        }
        var afterAvailable = partitions.After.Count > 0 && TrialReviewEvidence.LoadPartitionWords(repo, partitions.After, _ => words, after, ignoreMissing: true);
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
        var partial = TrialReviewEvidence.ReadBeforePartialMap(database, partialDigest, ignoreMissing: true);
        if (partial.Count == 0) return false;

        ReviewInputArtifact? artifact = null;
        if (inputReference is { } reference)
        {
            try { artifact = ReviewInputArtifacts.Read(database, reference); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException) { }
        }
        var caseWs = artifact?.Inputs.Cases.ToDictionary(c => c.CaseKey, c => c.WritingSystemId, StringComparer.Ordinal);
        var matched = new List<(string? Ws, TrialReviewObservation Obs)>();
        foreach (var obs in partial.Values)
        {
            if (!words.Contains(obs.Word)) continue;
            var ws = caseWs is not null && caseWs.TryGetValue(obs.CaseKey, out var foundWs) ? foundWs : null;
            matched.Add((ws, obs));
        }
        var frozen = TrialReviewEvidence.FreezeObservations(matched.Select(m => m.Obs).ToArray(), artifact?.BaselineFile);
        for (var i = 0; i < matched.Count; i++)
        {
            var obs = frozen[i];
            var assessed = obs.Morphology is null
                ? new AssessedWord(obs.Word, obs.Outcome, [])
                : TrialReviewEvidence.PartialWord(obs.Morphology) with { Outcome = obs.Outcome };
            target.TryAdd((matched[i].Ws, assessed.Word), assessed);
        }
        return true;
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

    internal static ReviewCaseDelta? ClassifyCase(
        ReviewPlannedCase planned, AssessedWord? beforeWord, AssessedWord? afterWord)
    {
        if (beforeWord is null && afterWord is null) return null;
        var bObs = ToObservation(planned.CaseKey, beforeWord);
        var aObs = ToObservation(planned.CaseKey, afterWord);
        var facts = new ReviewCaseFacts(planned.CaseKey, planned.WordKey, planned.Word, planned.WritingSystemId,
            bObs?.Morphology, aObs?.Morphology, planned.Assertions, planned.Memberships)
        {
            IdentityAvailable = !string.IsNullOrWhiteSpace(planned.CaseKey) &&
                !string.IsNullOrWhiteSpace(planned.WordKey) &&
                !string.IsNullOrWhiteSpace(planned.WritingSystemId),
        };
        return ReviewCaseClassifier.Compare(facts);
    }

    internal static IReadOnlyList<ExpectationRow> BuildExpectationRows(
        ReviewPlannedCase planned, AssessedWord? beforeWord, AssessedWord? afterWord)
    {
        if (planned.Assertions.Count == 0) return [];
        var delta = ClassifyCase(planned, beforeWord, afterWord);
        var beforeSide = delta?.Before ?? ReviewCaseSideFacts.NotMeasured;
        var afterSide = delta?.After ?? ReviewCaseSideFacts.NotMeasured;
        var rows = new ExpectationRow[planned.Assertions.Count];
        for (var i = 0; i < planned.Assertions.Count; i++)
        {
            var assertion = planned.Assertions[i];
            rows[i] = new ExpectationRow(assertion.Id,
                assertion.WholeWordNegative ? ExpectationAssertion.WholeWordNegative : ExpectationAssertion.CorrectReading,
                assertion.Authority, assertion.ActorId, assertion.RevisionId,
                string.IsNullOrEmpty(assertion.ReadingIdentity) ? null : assertion.ReadingIdentity, assertion.SourceRefs,
                ReviewReportRepository.ExpectationState(assertion, beforeSide),
                ReviewReportRepository.ExpectationState(assertion, afterSide))
            { Context = assertion.Context };
        }
        return rows;
    }

    internal static ReviewWordRow BuildWordRow(
        string project, ReviewReportId report, ReviewPlannedCase planned,
        AssessedWord? beforeWord, AssessedWord? afterWord)
    {
        var beforeObs = ToObservation(planned.CaseKey, beforeWord);
        var afterObs = ToObservation(planned.CaseKey, afterWord);
        var beforeReadings = ReadingCount(beforeObs, beforeWord);
        var afterReadings = ReadingCount(afterObs, afterWord);
        var hasReadings = beforeObs?.Morphology is not null || afterObs?.Morphology is not null;
        var link = hasReadings ? ChildTarget(project, report, planned.CaseKey, "readings") : null;
        if (planned.Memberships.Count == 0 && planned.Assertions.Count == 0)
        {
            var beforeSide = new WordSide(SideCompletion(beforeWord), [], beforeReadings, 0, 0, 0, 0, 0, 0, null, link);
            var afterSide = new WordSide(SideCompletion(afterWord), [], afterReadings, 0, 0, 0, 0, 0, 0, null, link);
            return new ReviewWordRow(planned.CaseKey, planned.WordKey, planned.Word, planned.WritingSystemId,
                beforeSide, afterSide, [], [], [], 0, 0,
                new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed,
                OrdinaryLinks(project, report, planned, link));
        }

        var delta = ClassifyCase(planned, beforeWord, afterWord);
        var referenceIds = planned.Memberships.Where(member => member.Role is "reference" or "regression")
            .SelectMany(member => member.ExpectationIds).ToHashSet(StringComparer.Ordinal);
        var bTotals = delta is null ? null : ReviewReportRepository.CountSide(delta, delta.Before, referenceIds);
        var aTotals = delta is null ? null : ReviewReportRepository.CountSide(delta, delta.After, referenceIds);
        var setIds = planned.Memberships.Select(m => m.SetId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var expectationsTotal = planned.Assertions.Select(a => a.Id).Distinct(StringComparer.Ordinal).LongCount();
        var links = new List<ReadTarget>();
        if (link is not null) links.Add(link);
        if (planned.Memberships.Count > 0) links.Add(ChildTarget(project, report, planned.CaseKey, "memberships"));
        if (planned.Assertions.Count > 0) links.Add(ChildTarget(project, report, planned.CaseKey, "expectations"));
        return new ReviewWordRow(planned.CaseKey, planned.WordKey, planned.Word, planned.WritingSystemId,
            new WordSide(delta?.Before.Completion ?? SideCompletion(beforeWord), delta?.Before.StopReasons ?? [], beforeReadings,
                bTotals?.ApprovedMatched, bTotals?.ApprovedMissing, bTotals?.ApprovedUnknown,
                bTotals?.ReferenceMatched, bTotals?.ReferenceMissing, bTotals?.ReferenceUnknown, null, link),
            new WordSide(delta?.After.Completion ?? SideCompletion(afterWord), delta?.After.StopReasons ?? [], afterReadings,
                aTotals?.ApprovedMatched, aTotals?.ApprovedMissing, aTotals?.ApprovedUnknown,
                aTotals?.ReferenceMatched, aTotals?.ReferenceMissing, aTotals?.ReferenceUnknown, null, link),
            delta?.Flags ?? [], [], setIds, planned.Memberships.Count, expectationsTotal,
            new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed, links);
    }

    // A case with no writing system also offers its empty expectations, as its stored row does.
    private static List<ReadTarget> OrdinaryLinks(string project, ReviewReportId report, ReviewPlannedCase planned,
        ReadTarget? readings)
    {
        var links = new List<ReadTarget>();
        if (readings is not null) links.Add(readings);
        if (string.IsNullOrWhiteSpace(planned.WritingSystemId))
            links.Add(ChildTarget(project, report, planned.CaseKey, "expectations"));
        return links;
    }

    internal static ReadTarget ChildTarget(string project, ReviewReportId report, string caseKey, string kind) =>
        new(TargetKind.Resource, kind,
            $"motif://projects/{Uri.EscapeDataString(project)}/trial-reports/{Uri.EscapeDataString(report.Value)}/cases/{Uri.EscapeDataString(caseKey)}/{kind}",
            null, null);

    internal static bool CanUseOmittedWordPage(ReviewPageRequest request)
    {
        if (request.Section != "wordforms" || request.Flag is not null) return false;
        if (request.Filter is not (null or "unchanged" or "review")) return false;
        if (request.Outcome is null) return true;
        var tokens = request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Any(t => t is "parsed" or "no-parse");
    }

    internal static bool CanUseOmittedMembershipPage(ReviewPageRequest request)
    {
        if (request.Flag is not null) return false;
        if (request.Filter is not (null or "unchanged" or "review")) return false;
        if (request.Outcome is null) return true;
        var tokens = request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Any(t => t is "parsed" or "no-parse");
    }

    internal static HashSet<string>? ParseSetSelector(string? selector) =>
        selector is null ? null
        : selector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

    internal static HashSet<string> ReadMaterialCaseKeys(
        SqliteConnection connection, SqliteTransaction transaction, string reportId)
    {
        var materialKeys = new HashSet<string>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CaseKey FROM ReviewReportCases WHERE ReportId = $report;";
        command.Parameters.AddWithValue("$report", reportId);
        using var reader = command.ExecuteReader();
        while (reader.Read()) materialKeys.Add(reader.GetString(0));
        return materialKeys;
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

    internal static bool HasEligibleReadingAssertion(ReviewPlannedCase planned) =>
        planned.Assertions.Any(a => a.Eligible && !a.WholeWordNegative);

    internal static HashSet<string> FindMissingExpectationCases(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        DeltaHeader header, IReadOnlyList<ReviewPlannedCase> candidates)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        if (candidates.Count == 0) return missing;
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in candidates) words.Add(item.Word);
        var evidence = LoadEvidenceForWords(database, connection, transaction, header, words);
        if (!evidence.AfterAvailable) throw new ReviewDetailUnavailableException();
        foreach (var item in candidates)
        {
            if (missing.Contains(item.CaseKey)) continue;
            evidence.TryGetBefore(item.WritingSystemId, item.Word, out var bw);
            if (!evidence.TryGetAfter(item.WritingSystemId, item.Word, out var aw))
                throw new ReviewDetailUnavailableException();
            if (ClassifyCase(item, bw, aw)?.After.MissingExpectationIds.Count > 0)
                missing.Add(item.CaseKey);
        }
        return missing;
    }

    internal static bool MatchesOmittedCase(ReviewPageRequest request, bool isParsed, bool hasMissingExpectation = false)
    {
        if (request.Filter == "review" && isParsed && !hasMissingExpectation) return false;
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

        var partitions = LoadPartitions(connection, transaction, header);
        var repo = new AssessmentRepository(database);
        var beforeWork = repo.ReadWordWorkByPartition(partitions.Before);
        var afterWork = repo.ReadWordWorkByPartition(partitions.After);
        var beforeUnpart = partitions.Before.Any(p => p.WritingSystemId is null);
        var afterUnpart = partitions.After.Any(p => p.WritingSystemId is null);
        static bool TryWork(Dictionary<(string? WritingSystemId, string Word), (bool IsIncomplete, long? ParserWork)> map,
            bool unpart, string? ws, string word, out (bool IsIncomplete, long? ParserWork) work) =>
            map.TryGetValue((ws, word), out work) || (unpart && ws is not null && map.TryGetValue((null, word), out work));

        var requests = inputs.Cases.ToLookup(item => (item.WritingSystemId, item.Word));
        var matchingUnchanged = new List<ReviewPlannedCase>();
        foreach (var group in requests)
        {
            var canonical = group.OrderBy(item => item.CaseKey, StringComparer.Ordinal).First();
            if (storedKeys.Contains(canonical.CaseKey)) continue;
            if (!TryWork(beforeWork, beforeUnpart, canonical.WritingSystemId, canonical.Word, out var bw) ||
                !TryWork(afterWork, afterUnpart, canonical.WritingSystemId, canonical.Word, out var aw))
                continue;
            if (bw.IsIncomplete || aw.IsIncomplete || bw.ParserWork is not { } bp || aw.ParserWork is not { } ap || bp != ap)
                continue;
            matchingUnchanged.Add(canonical);
        }
        var total = matchingUnchanged.Count;
        if (startIndex >= total || limit <= 0)
            return (total, []);

        var slice = matchingUnchanged.Skip(startIndex).Take(limit).ToArray();
        var words = new HashSet<string>(slice.Select(c => c.Word), StringComparer.Ordinal);
        var evidence = LoadEvidenceForWords(database, connection, transaction, header, words);
        var rows = new List<ReviewWordRow>(slice.Length);
        foreach (var item in slice)
        {
            evidence.TryGetBefore(item.WritingSystemId, item.Word, out var bw);
            evidence.TryGetAfter(item.WritingSystemId, item.Word, out var aw);
            var matching = requests[(item.WritingSystemId, item.Word)];
            var memberships = matching.SelectMany(candidate => candidate.Memberships).ToArray();
            rows.Add(new ReviewWordRow(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId,
                new WordSide(Completion.Complete, [], bw?.Morphology?.Analyses.Count, null, null, null, null, null, null, null, null),
                new WordSide(Completion.Complete, [], aw?.Morphology?.Analyses.Count, null, null, null, null, null, null, null, null),
                [], [], memberships.Select(m => m.SetId).Distinct(StringComparer.Ordinal).ToArray(),
                memberships.Length, matching.Sum(c => c.Assertions.Count),
                new WorkChange(0.0, 1, inputs.ScopeDigest, WorkComparison.Comparable, []), Attribution.NotAttributed,
                [new ReadTarget(TargetKind.Tool, "Word detail", null, "motif_proposal_trial",
                    new ReadArguments(ProposalId: inputs.ProposalId))]));
        }
        return (total, rows);
    }

    internal static (long TotalInSection, long TotalMatching, IReadOnlyList<ReviewWordRow> PageRows, bool HasMore) BuildParserWorkPage(
        MotifDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        DeltaHeader header, FrozenReviewInputs inputs, ReviewPageRequest request, int startIndex, int limit)
    {
        var requests = inputs.Cases.ToLookup(item => (item.WritingSystemId, item.Word));
        var totalInSection = header.Summary.Summary.SectionCounts.FirstOrDefault(s => s.Section == "parser-work")?.Total
            ?? requests.Count;

        if (request.Flag is not null || request.Filter == "incomplete")
            return (totalInSection, 0, [], false);

        var partitions = LoadPartitions(connection, transaction, header);
        var repo = new AssessmentRepository(database);
        var beforeWork = partitions.Before.Count > 0 ? repo.ReadWordWorkByPartition(partitions.Before) : [];
        var afterWork = partitions.After.Count > 0 ? repo.ReadWordWorkByPartition(partitions.After) : [];
        var beforeUnpart = partitions.Before.Any(p => p.WritingSystemId is null);
        var afterUnpart = partitions.After.Any(p => p.WritingSystemId is null);

        var incompleteCaseKeys = new HashSet<string>(StringComparer.Ordinal);
        using (var incompleteCmd = connection.CreateCommand())
        {
            incompleteCmd.Transaction = transaction;
            incompleteCmd.CommandText =
                "SELECT CaseKey FROM ReviewReportCases WHERE ReportId=$report AND " +
                "(json_extract(FactsJson,'$.before.completion')!='complete' OR json_extract(FactsJson,'$.after.completion')!='complete');";
            incompleteCmd.Parameters.AddWithValue("$report", request.ReportId.Value);
            using var reader = incompleteCmd.ExecuteReader();
            while (reader.Read()) incompleteCaseKeys.Add(reader.GetString(0));
        }

        static bool TryWork(Dictionary<(string? WritingSystemId, string Word), (bool IsIncomplete, long? ParserWork)> map,
            bool unpart, string? ws, string word, out (bool IsIncomplete, long? ParserWork) work) =>
            map.TryGetValue((ws, word), out work) || (unpart && ws is not null && map.TryGetValue((null, word), out work));

        static int OutcomeRank(string outcome) => outcome switch
        {
            "work-increase" => 0,
            "work-decrease" => 1,
            "work-unavailable" => 2,
            "work-unchanged" => 3,
            _ => 4,
        };

        static double SortPercent(string outcome, double? percent) =>
            percent is not { } p ? double.NegativeInfinity
            : outcome == "work-decrease" ? p : -p;

        var summaryWork = header.Summary.Summary.ParserWork;
        var scopeReasons = summaryWork.ReasonCodes
            .Where(r => r is not ("incomplete-or-missing-work" or "zero-baseline-work" or "work-overflow" or "baseline-extra-cases-excluded"))
            .ToArray();
        var setFilter = ParseSetSelector(request.Set);
        var outcomeFilter = request.Outcome is null ? null
            : request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);

        var entries = new List<(ReviewPlannedCase Canonical, string Outcome, double? Percent, string[] Reasons, int GroupIndex)>(requests.Count);
        var groupIndex = 0;
        foreach (var group in requests)
        {
            var currentIndex = groupIndex++;
            var canonical = group.OrderBy(item => item.CaseKey, StringComparer.Ordinal).First();
            if (setFilter is not null && !group.Any(c => c.Memberships.Any(m => setFilter.Contains(m.SetId))))
                continue;

            var hasBefore = TryWork(beforeWork, beforeUnpart, canonical.WritingSystemId, canonical.Word, out var bw);
            var hasAfter = TryWork(afterWork, afterUnpart, canonical.WritingSystemId, canonical.Word, out var aw);
            var groupIncomplete = group.Any(c => incompleteCaseKeys.Contains(c.CaseKey));

            double? percent = null;
            List<string>? reasons = scopeReasons.Length > 0 ? [.. scopeReasons] : null;
            if (!hasBefore || !hasAfter || bw.IsIncomplete || aw.IsIncomplete || groupIncomplete ||
                bw.ParserWork is null or < 0 || aw.ParserWork is null or < 0)
            {
                (reasons ??= []).Add("incomplete-or-missing-work");
            }
            else if (bw.ParserWork.Value == 0)
            {
                (reasons ??= []).Add("zero-baseline-work");
            }
            else if (reasons is null)
            {
                percent = ReviewWorkComparison.PercentChange(bw.ParserWork.Value, aw.ParserWork.Value);
                if (percent is null) (reasons ??= []).Add("work-overflow");
            }

            var outcome = percent switch
            {
                > 0 => "work-increase",
                < 0 => "work-decrease",
                0 => "work-unchanged",
                _ => "work-unavailable",
            };
            var changed = percent is not null and not 0;
            if (outcomeFilter is not null && !outcomeFilter.Contains(outcome)) continue;
            if (request.Filter is "changed" or "review" && !changed) continue;
            if (request.Filter == "unchanged" && changed) continue;

            entries.Add((canonical, outcome, percent,
                reasons is null ? [] : reasons.Distinct(StringComparer.Ordinal).ToArray(),
                currentIndex));
        }

        entries.Sort(static (a, b) =>
        {
            var cmp = OutcomeRank(a.Outcome).CompareTo(OutcomeRank(b.Outcome));
            if (cmp != 0) return cmp;
            cmp = SortPercent(a.Outcome, a.Percent).CompareTo(SortPercent(b.Outcome, b.Percent));
            return cmp != 0 ? cmp : a.GroupIndex.CompareTo(b.GroupIndex);
        });

        var totalMatching = entries.Count;
        if (startIndex >= totalMatching || limit <= 0)
            return (totalInSection, totalMatching, [], false);

        var sliceCount = Math.Min(limit, totalMatching - startIndex);
        var slice = entries.GetRange(startIndex, sliceCount);
        var words = new HashSet<string>(slice.Select(e => e.Canonical.Word), StringComparer.Ordinal);
        var evidence = LoadEvidenceForWords(database, connection, transaction, header, words, partitions);

        static WordSide Side(TrialReviewObservation? observation) => new(
            observation?.Completion ?? Completion.NotMeasured,
            observation?.StopReasons ?? [],
            observation?.Morphology?.Analyses.Count,
            null, null, null, null, null, null, null, null);

        var rows = new List<ReviewWordRow>(slice.Count);
        foreach (var entry in slice)
        {
            var item = entry.Canonical;
            evidence.TryGetBefore(item.WritingSystemId, item.Word, out var bWord);
            evidence.TryGetAfter(item.WritingSystemId, item.Word, out var aWord);
            var bObs = ToObservation(item.CaseKey, bWord);
            var aObs = ToObservation(item.CaseKey, aWord);
            var matching = requests[(item.WritingSystemId, item.Word)];
            var memberships = matching.SelectMany(candidate => candidate.Memberships).ToArray();
            var comparison = entry.Reasons.Length == 0
                ? new WorkChange(entry.Percent, 1, summaryWork.ScopeDigest, WorkComparison.Comparable, [])
                : new WorkChange(null, 1, summaryWork.ScopeDigest, WorkComparison.NotComparable, entry.Reasons);
            rows.Add(new ReviewWordRow(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId,
                Side(bObs), Side(aObs), [], [],
                memberships.Select(member => member.SetId).Distinct(StringComparer.Ordinal).ToArray(),
                memberships.Length, matching.Sum(candidate => candidate.Assertions.Count),
                comparison, Attribution.NotAttributed,
                [new ReadTarget(TargetKind.Tool, "Word detail", null, "motif_proposal_trial",
                    new ReadArguments(ProposalId: inputs.ProposalId, Report: request.ReportId.Value))]));
        }
        return (totalInSection, totalMatching, rows, startIndex + rows.Count < totalMatching);
    }
}
