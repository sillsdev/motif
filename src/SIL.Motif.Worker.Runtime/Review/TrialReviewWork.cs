using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Runtime.Review;

internal static class TrialReviewWork
{
    internal static ReviewWorkInputs? Read(MotifDatabase database, TrialJobInput input, string? resultJson,
        FrozenReviewInputs inputs, BaselineToken baseline, TrialReviewLedger ledger)
    {
        if (input.ReviewCounterSemantics is null || input.ReviewBaselines is null || resultJson is null || inputs.ParserDigest is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (!document.RootElement.TryGetProperty("reviewCounterSemantics", out var semantics) ||
                !semantics.TryGetInt32(out var afterSemantics) || afterSemantics != input.ReviewCounterSemantics ||
                !document.RootElement.TryGetProperty("reviewAfter", out var json) || json.ValueKind != JsonValueKind.Array) return null;
            var afterPartitions = json.Deserialize<ReviewAfterPartition[]>(MotifJson.CreateOptions());
            if (afterPartitions is null) return null;
            var beforeParts = input.ReviewBaselines.Select(part => (part.WritingSystemId,
                ReviewInputPartitions.ResolveCaseKeys(inputs, part.WritingSystemId, part.CaseKeys), part.AssessmentIds)).ToArray();
            var afterParts = afterPartitions.Select(part => (part.WritingSystemId,
                ReviewInputPartitions.ResolveCaseKeys(inputs, part.WritingSystemId, part.CaseKeys), part.AssessmentIds)).ToArray();
            var after = Side(database, afterParts, inputs, ledger.After, baseline, input.ReviewCounterSemantics.Value, null);
            if (after is null) return null;
            var before = Side(database, beforeParts, inputs, ledger.Before, baseline, input.ReviewCounterSemantics.Value,
                after.Value.TimeLimits);
            if (before is null) return null;
            return DeduplicateRequests(inputs, new ReviewWorkInputs(before.Value.Scope, after.Value.Scope,
                inputs.Cases.Select(item => item.CaseKey).ToArray(), before.Value.Cases, after.Value.Cases));
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        { return null; }
    }

    internal static ReviewWorkInputs DeduplicateRequests(FrozenReviewInputs inputs, ReviewWorkInputs work)
    {
        var groups = inputs.Cases.GroupBy(item => (item.WritingSystemId, item.Word))
            .Select(group => group.Select(item => item.CaseKey).Order(StringComparer.Ordinal).ToArray()).ToArray();
        IReadOnlyList<ReviewWorkCase> Reduce(IReadOnlyList<ReviewWorkCase> side)
        {
            var index = side.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
            return groups.Select(keys =>
            {
                var rows = keys.Select(key => index.GetValueOrDefault(key)).ToArray();
                var value = rows[0]?.Work;
                return new ReviewWorkCase(keys[0], rows.All(row => row is { Complete: true } && row.Work == value), value);
            }).ToArray();
        }
        return work with { RequiredCases = groups.Select(keys => keys[0]).ToArray(),
            Before = Reduce(work.Before), After = Reduce(work.After) };
    }

    private static (ReviewWorkScope Scope, IReadOnlyList<ReviewWorkCase> Cases, IReadOnlyDictionary<string, int?> TimeLimits)? Side(MotifDatabase database,
        (string? WritingSystemId, IReadOnlyList<string> CaseKeys, IReadOnlyList<string> AssessmentIds)[] partitions,
        FrozenReviewInputs inputs, IReadOnlyList<TrialReviewObservation> observations, BaselineToken baseline, int semantics,
        IReadOnlyDictionary<string, int?>? currentLimits)
    {
        var repository = new AssessmentRepository(database);
        var planned = inputs.Cases.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        var observed = observations.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        var cases = new List<ReviewWorkCase>();
        var settings = new List<object>();
        var tokenisers = new List<object>();
        var limits = new Dictionary<string, int?>(StringComparer.Ordinal);
        var assessors = new HashSet<string>(StringComparer.Ordinal);
        var parsers = new HashSet<string>(StringComparer.Ordinal);
        var caps = new HashSet<long?>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var partition in partitions.OrderBy(item => item.WritingSystemId, StringComparer.Ordinal))
        {
            var records = partition.AssessmentIds.Select(repository.GetHeader)
                .Where(record => record is not null && record.Kind == AssessmentKinds.Coverage)
                .Cast<AssessmentRecord>()
                .ToArray();
            if (records.Length != 1 || records[0].Invocation is not { } invocation) return null;
            var record = records[0];
            if (!new BeforeAssessmentBindingRepository(database).MatchesBaseline(record, baseline) ||
                invocation.ExecutableBytesSha256 != inputs.ParserDigest) return null;
            var limitKey = partition.WritingSystemId ?? string.Empty;
            limits[limitKey] = invocation.PerWordTimeoutMs;
            // Before-evidence parsed under a smaller limit with no timed-out word compares as if under the current one.
            var timeout = currentLimits is not null && currentLimits.TryGetValue(limitKey, out var current) &&
                invocation.PerWordTimeoutMs != current &&
                invocation.PerWordTimeoutMs is { } storedMs && current is { } currentMs && storedMs <= currentMs &&
                !repository.HasTimedOutWord(record.AssessmentId)
                ? current : invocation.PerWordTimeoutMs;
            assessors.Add(record.Assessor);
            parsers.Add(invocation.ExecutableBytesSha256);
            caps.Add(invocation.PerWordParserWorkLimit.Work);
            var keys = partition.CaseKeys.Order(StringComparer.Ordinal).ToArray();
            settings.Add(new { partition.WritingSystemId, keys, PerWordTimeoutMs = timeout,
                invocation.PerWordParserWorkLimit, invocation.Threads });
            tokenisers.Add(new { partition.WritingSystemId, record.TokeniserName, record.TokeniserVersion });
            var wordWork = repository.ReadWordWorkByPartition([(partition.WritingSystemId, [record.AssessmentId])]);
            var selectionWords = record.Selection.Words.ToHashSet(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (!seen.Add(key) || !planned.TryGetValue(key, out var item) || item.WritingSystemId != partition.WritingSystemId ||
                    !selectionWords.Contains(item.Word)) return null;
                if (!wordWork.TryGetValue((partition.WritingSystemId, item.Word), out var row)) return null;
                var complete = observed.TryGetValue(key, out var observation) && observation.Completion == Completion.Complete && !row.IsIncomplete;
                cases.Add(new ReviewWorkCase(key, complete, row.ParserWork));
            }
        }
        if (seen.Count != planned.Count || assessors.Count != 1 || parsers.Count != 1) return null;
        var baselineDigest = Digest(baseline);
        return (new ReviewWorkScope(inputs.ScopeDigest, baselineDigest, assessors.Single(), parsers.Single(), semantics.ToString(),
            Digest(settings), Digest(tokenisers)) { WorkCap = caps.Count == 1 ? caps.Single() : null }, cases, limits);
    }

    private static string Digest<T>(T value) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, MotifJson.CreateOptions())));
}
