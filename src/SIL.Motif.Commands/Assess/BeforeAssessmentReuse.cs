using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Assess;

internal static class BeforeAssessmentReuse
{
    public static bool MatchesBaseline(MotifDatabase database, AssessmentRecord before, AssessmentRecord after)
    {
        if (before.BaselineToken == after.BaselineToken) return true;
        try
        {
            var first = JsonSerializer.Deserialize<BaselineToken>(before.BaselineToken, MotifJson.CreateOptions());
            var second = JsonSerializer.Deserialize<BaselineToken>(after.BaselineToken, MotifJson.CreateOptions());
            return second is not null && (second.HasSameSemanticIdentity(first) ||
                new BeforeAssessmentBindingRepository(database).Contains(before.AssessmentId, second.SemanticIdentity));
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException) { return false; }
    }

    /// <summary>The limits a Trial measures under, and where the time limit came from when an earlier measurement set it.</summary>
    /// <param name="Limits">The limits to measure under.</param>
    /// <param name="Detail">The earlier measurement whose time limit was kept, or null when the policy's own limit stands.</param>
    internal sealed record AdoptedSafetyNet(TrialLimits Limits, string? Detail);

    /// <summary>
    /// The limits a Trial measures under, with the wall-clock safety net an earlier measurement of this Baseline used when
    /// that net is at least as long as the one the project's parse rate sizes now. The net is re-sized from the latest
    /// parse rate on every run, so no earlier measurement would match it again; the parser work limit is what stops a
    /// word, and the net only has to be generous. Keeping the longer of the two lets a repeat Trial match by the limit
    /// exactly, while a net born of a small or fast run can never pin a shorter limit than the policy now asks for.
    /// </summary>
    /// <param name="database">The project's store, for its earlier measurements.</param>
    /// <param name="baseline">The Baseline the Trial measures.</param>
    /// <param name="limits">The limits resolved from the project's policy.</param>
    /// <param name="parserPath">The parser the Trial measures with; only a measurement by the same bytes is followed.</param>
    internal static AdoptedSafetyNet AdoptEarlierSafetyNet(MotifDatabase database, BaselineToken baseline, TrialLimits limits,
        string? parserPath)
    {
        var kept = new AdoptedSafetyNet(limits, null);
        if (limits.PerWordLimit is not { } current || parserPath is null) return kept;
        try
        {
            var parserHash = BatchInvocationEvidence.DigestFile(parserPath);
            var assessments = new AssessmentRepository(database);
            var bound = new BeforeAssessmentBindingRepository(database).Find(baseline.SemanticIdentity,
                AssessmentKind.ParseTime.ToStoredKind());
            var candidates = assessments.ListRecentBaselineHeaders(AssessmentKind.ParseTime.ToStoredKind(), 50).ToList();
            // The evidence the last Apply bound leads, whatever the newest header says: a later standalone assess
            // may have used another limit, and reuse needs the limit of the evidence it will actually take.
            if (bound is not null && assessments.GetHeader(bound) is { } promoted)
            {
                candidates.RemoveAll(item => item.AssessmentId == bound);
                candidates.Insert(0, promoted);
            }
            foreach (var record in candidates)
            {
                if (record.Assessor != PanGlossAssessor.AssessorName) continue;
                var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions());
                if (record.AssessmentId != bound && !baseline.HasSameSemanticIdentity(token)) continue;
                var invocation = record.Invocation;
                if (invocation is null || invocation.StoppedWordRetry is not null ||
                    invocation.ExecutableBytesSha256 != parserHash ||
                    invocation.PerWordParserWorkLimit != limits.PerWordParserWorkLimit ||
                    invocation.PerWordTimeoutMs is not { } milliseconds) continue;
                if (milliseconds < current.TotalMilliseconds) return kept;
                return new AdoptedSafetyNet(limits with { PerWordLimit = TimeSpan.FromMilliseconds(milliseconds) },
                    $"time limit {milliseconds} ms kept from {(record.AssessmentId == bound ? "Apply-bound " : string.Empty)}assessment {record.AssessmentId} saved {record.SavedUtc}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or KeyNotFoundException)
        {
            return kept;
        }
        return kept;
    }

    /// <summary>The earlier evidence that serves a Trial's before-parse, or why the closest candidate did not.</summary>
    /// <param name="AssessmentId">The reusable assessment, or null when the words must be parsed.</param>
    /// <param name="Refusal">Why the closest candidate was refused; null when reuse succeeded.</param>
    internal sealed record ReuseDecision(string? AssessmentId, string? Refusal);

    /// <summary>
    /// Finds earlier evidence that serves this measurement. Precedence: the before-assessment the last Apply bound to this
    /// Baseline is tried first, then the newest baseline headers; a newer header never displaces a valid bound one. Every
    /// candidate must share the grammar (same Baseline identity), parser bytes and version, grammar export format,
    /// expectations, work limit and word list, and every one of its words must have completed. A per-word time limit
    /// smaller than or equal to the current one is accepted because each stored word completed inside it, so it would
    /// complete again inside the larger limit; a larger stored limit is refused, since a slow word may have fitted it
    /// and would time out now. A timed-out or capped word is never reused.
    /// </summary>
    internal static ReuseDecision Find(MotifDatabase database, AssessmentRepository assessments, BaselineToken baseline,
        Selection selection, AssessmentScope.Words scope, LcmCache cache, string parserPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? closest = null;
        try
        {
            var parserHash = BatchInvocationEvidence.DigestFile(parserPath);
            var version = ParserExecutableIdentity.ReadFreshVersion(parserPath);
            if (version == "unavailable") return new(null, "the parser version is unavailable");
            var expected = ApprovedExpectationsDigest.Compute(ApprovedMorphologyReader.Read(cache,
                ApprovedMorphologyReader.FormsOf(scope.ParsedWords)));
            var bound = new BeforeAssessmentBindingRepository(database).Find(baseline.SemanticIdentity,
                AssessmentKind.ParseTime.ToStoredKind());
            var candidates = assessments.ListRecentBaselineHeaders(AssessmentKind.ParseTime.ToStoredKind(), 50).ToList();
            if (bound is not null && assessments.GetHeader(bound) is { } promoted)
            {
                candidates.RemoveAll(item => item.AssessmentId == bound);
                candidates.Insert(0, promoted);
            }
            var any = false;
            foreach (var record in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.Assessor != PanGlossAssessor.AssessorName) continue;
                var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions());
                var isBound = record.AssessmentId == bound;
                if (!isBound && !baseline.HasSameSemanticIdentity(token)) continue;
                any = true;
                var why = HeaderRefusal(record, parserHash, version, cache, scope, expected, selection);
                if (why is not null)
                {
                    if (isBound || closest is null) closest = (isBound ? "bound before-evidence " : "newest evidence ") + why;
                    continue;
                }
                var invocation = record.Invocation!;
                var stored = ScopeCodec.ReadTrial(record.ScopeJson, "reuse");
                var collected = stored.Collect.Count == 0
                    ? new[] { AssessmentKind.ParseTime, AssessmentKind.ObjectTiming, AssessmentKind.Correctness }
                    : stored.Collect;
                if (!stored.Words.SequenceEqual(scope.WordForms, StringComparer.Ordinal) ||
                    !collected.ToHashSet().SetEquals(scope.Collect))
                {
                    closest ??= "the stored scope differs";
                    continue;
                }
                if (!Matches(invocation.SourcePath, invocation.SourceBytesSha256) ||
                    !Matches(invocation.WordsPath, invocation.WordsSha256) ||
                    !Matches(invocation.TsvPath, invocation.TsvSha256) ||
                    !Matches(invocation.StandardErrorPath, invocation.StandardErrorSha256) ||
                    !Matches(invocation.AnalysesPath, invocation.AnalysesSha256) ||
                    ((invocation.ImportedSnapshotPath is null) != (invocation.ImportedSnapshotSha256 is null)) ||
                    (invocation.ImportedSnapshotPath is not null &&
                        !Matches(invocation.ImportedSnapshotPath, invocation.ImportedSnapshotSha256)) ||
                    (record.CachePath is not null && !Matches(record.CachePath, record.CacheDigest)))
                {
                    if (isBound || closest is null) closest = "a stored evidence file is missing or changed";
                    continue;
                }
                var detail = assessments.GetSelected(record.AssessmentId);
                if (detail.Words is null || detail.Words.Count != scope.ParsedWords.Count ||
                    detail.Words.Any(word => word.IsIncomplete) || !detail.Words.Select(word => word.Word)
                    .ToHashSet(StringComparer.Ordinal).SetEquals(scope.ParsedWords))
                {
                    if (isBound || closest is null) closest = "a stored word timed out, was capped or is missing";
                    continue;
                }
                if (scope.Collect.Contains(AssessmentKind.ObjectTiming))
                {
                    var timing = assessments.ListByInvocationAndKind(invocation.InvocationId, AssessmentKinds.ObjectTiming)
                        .FirstOrDefault(item => item.Selection.Sha256 == selection.Sha256 &&
                            item.Selection.Words.SequenceEqual(selection.Words, StringComparer.Ordinal));
                    if (timing is null || !Matches(timing.CachePath, timing.CacheDigest)) continue;
                    PanGlossBatchStatisticsReader.ReadWords(timing.CachePath!, scope.ParsedWords);
                }
                if (scope.Collect.Contains(AssessmentKind.Correctness))
                {
                    var sibling = assessments.ListByInvocationAndKind(invocation.InvocationId, AssessmentKinds.Correctness)
                        .FirstOrDefault(item => item.Selection.Sha256 == selection.Sha256 &&
                            item.Selection.Words.SequenceEqual(selection.Words, StringComparer.Ordinal));
                    if (sibling is null) continue;
                    var correctness = assessments.GetSelected(sibling.AssessmentId).Words;
                    if (correctness is null || correctness.Count != scope.ParsedWords.Count ||
                        correctness.Any(word => word.Correctness is null || word.IsIncomplete) ||
                        !correctness.Select(word => word.Word).ToHashSet(StringComparer.Ordinal).SetEquals(scope.ParsedWords))
                        continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                return new(record.AssessmentId, null);
            }
            if (!any) closest = "no earlier before-evidence for this grammar";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or KeyNotFoundException or ReportRefusalException or
            AssessmentExpiredException)
        {
            return new(null, "stored evidence could not be read");
        }
        return new(null, closest ?? "no earlier evidence matched");
    }

    /// <summary>Why a candidate cannot serve the measurement, from its header alone; null when the header qualifies.</summary>
    private static string? HeaderRefusal(AssessmentRecord record, string parserHash, string version, LcmCache cache,
        AssessmentScope.Words scope, string expected, Selection selection)
    {
        var invocation = record.Invocation;
        if (invocation is null) return "has no recorded invocation";
        if (invocation.StoppedWordRetry is not null) return "was a stopped-word retry";
        if (invocation.ExecutableBytesSha256 != parserHash || invocation.ExecutableVersion != version)
            return "was parsed by a different parser";
        if (invocation.GrammarExportFormat is null ||
            invocation.GrammarExportFormat != GrammarExportFormats.ForPath(cache.ProjectId.Path))
            return "used a different grammar export format";
        if (scope.Collect.Contains(AssessmentKind.Correctness) && invocation.ApprovedExpectationsSha256 != expected)
            return "used different approved expectations";
        if (invocation.CollectStatistics != scope.Collect.Contains(AssessmentKind.ObjectTiming))
            return "collected different statistics";
        if (invocation.PerWordParserWorkLimit != scope.PerWordParserWorkLimit)
            return "used a different parser work limit";
        if (!TimeLimitServes(invocation.PerWordTimeoutMs, scope.PerWordLimit))
            return $"used a per-word time limit of {invocation.PerWordTimeoutMs?.ToString() ?? "none"} ms, which is not " +
                $"within the current {(scope.PerWordLimit is { } limit ? (int)limit.TotalMilliseconds + " ms" : "none")}";
        if (!record.Selection.HashMatchesStoredWords() || record.Selection.Sha256 != selection.Sha256 ||
            !record.Selection.Words.SequenceEqual(selection.Words, StringComparer.Ordinal))
            return "covers a different word list";
        return null;
    }

    /// <summary>
    /// Whether words that completed under the stored limit are still valid under the current one: a smaller or equal stored
    /// limit qualifies because every stored word finished inside it; a larger or missing stored limit does not.
    /// </summary>
    internal static bool TimeLimitServes(int? storedMilliseconds, TimeSpan? current) =>
        storedMilliseconds is null ? current is null
            : current is { } now && storedMilliseconds <= (int)now.TotalMilliseconds;

    private static bool Matches(string? path, string? digest) =>
        !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(digest) &&
        BatchInvocationEvidence.DigestFile(path) == digest;
}
