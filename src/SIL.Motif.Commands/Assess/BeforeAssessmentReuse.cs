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
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Assess;

internal static class BeforeAssessmentReuse
{
    public static bool MatchesBaseline(MotifDatabase database, AssessmentRecord before, AssessmentRecord after)
    {
        if (before.BaselineToken == after.BaselineToken) return true;
        try
        {
            var second = JsonSerializer.Deserialize<BaselineToken>(after.BaselineToken, MotifJson.CreateOptions());
            return second is not null && new BeforeAssessmentBindingRepository(database).MatchesBaseline(before, second);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException) { return false; }
    }

    /// <summary>Records that evidence of an earlier save stands for this Baseline, so a Trial can compare with it.</summary>
    internal static void Carry(MotifDatabase database, AssessmentRepository assessments, IReadOnlyList<string> ids,
        BaselineToken baseline)
    {
        var bindings = new BeforeAssessmentBindingRepository(database);
        var carried = ids.Where(id => assessments.GetHeader(id) is { } header && !bindings.MatchesBaseline(header, baseline))
            .ToArray();
        if (carried.Length > 0) bindings.BindAll(carried, baseline.SemanticIdentity);
    }

    /// <summary>The limits a Trial measures under, and where the time limit came from when an earlier measurement set it.</summary>
    /// <param name="Limits">The limits to measure under.</param>
    /// <param name="Detail">The earlier measurement whose time limit was kept, or null when the policy's own limit stands.</param>
    internal sealed record AdoptedSafetyNet(TrialLimits Limits, string? Detail);

    private static readonly AssessmentKind[] DefaultWordCollect = [AssessmentKind.Coverage, AssessmentKind.Correctness];

    internal static string PrimaryKind(IReadOnlyList<AssessmentKind> collect) =>
        collect.Count == 0 || collect.Contains(AssessmentKind.Coverage)
            ? AssessmentKind.Coverage.ToStoredKind()
            : collect.Contains(AssessmentKind.Correctness)
                ? AssessmentKind.Correctness.ToStoredKind()
                : collect[0].ToStoredKind();

    private static bool CollectMatches(string scopeJson, IReadOnlyList<AssessmentKind> requested)
    {
        var stored = ScopeCodec.ReadTrial(scopeJson, "reuse");
        var collected = stored.Collect.Count == 0 ? DefaultWordCollect : stored.Collect;
        var expected = requested.Count == 0 ? DefaultWordCollect : requested;
        return collected.ToHashSet().SetEquals(expected);
    }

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
    /// <param name="kind">The primary stored Assessment kind to look up; defaults to Coverage.</param>
    /// <param name="collect">When supplied, only earlier measurements with the exact same collect set qualify.</param>
    internal static AdoptedSafetyNet AdoptEarlierSafetyNet(MotifDatabase database, BaselineToken baseline, TrialLimits limits,
        string? parserPath, string? kind = null, IReadOnlyList<AssessmentKind>? collect = null)
    {
        var kept = new AdoptedSafetyNet(limits, null);
        if (limits.PerWordLimit is not { } current || parserPath is null) return kept;
        try
        {
            var storedKind = kind ?? (collect is not null ? PrimaryKind(collect) : AssessmentKind.Coverage.ToStoredKind());
            var parserHash = BatchInvocationEvidence.DigestFile(parserPath);
            var assessments = new AssessmentRepository(database);
            var bound = new BeforeAssessmentBindingRepository(database).Find(baseline.SemanticIdentity, storedKind);
            var candidates = assessments.ListRecentBaselineHeaders(storedKind, 50).ToList();
            // Apply-bound evidence leads: reuse needs the limit of the evidence it will take.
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
                if (collect is not null && !CollectMatches(record.ScopeJson, collect)) continue;
                var invocation = record.Invocation;
                if (invocation is null || invocation.StoppedWordRetry is { SecondPassWorkLimit: null } ||
                    invocation.ExecutableBytesSha256 != parserHash ||
                    invocation.PerWordParserWorkLimit != limits.PerWordParserWorkLimit ||
                    invocation.PerWordTimeoutMs is not { } milliseconds) continue;
                // A smaller stored limit still serves reuse under the current one, so keep looking for a longer net.
                if (milliseconds < current.TotalMilliseconds) continue;
                return new AdoptedSafetyNet(limits with { PerWordLimit = TimeSpan.FromMilliseconds(milliseconds) },
                    $"time limit {milliseconds} ms kept from {(record.AssessmentId == bound ? "Apply-bound " : string.Empty)}assessment {record.AssessmentId} saved {record.SavedUtc}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or KeyNotFoundException or ReportRefusalException)
        {
            return kept;
        }
        return kept;
    }

    // A record that measured words again serves only a Trial with the same second-pass limit, never a plain Assess.
    private static bool SecondPassAgrees(BatchInvocationEvidence? invocation, TrialLimits? requested) =>
        invocation?.SecondPassWorkLimit is not { } stored || requested?.PerWordParserWorkLimit == stored;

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
        Selection selection, AssessmentScope.Words scope, LcmCache cache, string parserPath, CancellationToken cancellationToken,
        EarlierSave? earlierSave = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? closest = null;
        try
        {
            var parserHash = BatchInvocationEvidence.DigestFile(parserPath);
            var check = ParserExecutableIdentity.CheckVersion(parserPath, fresh: true);
            var version = check.Version;
            if (version == "unavailable") return new(null, check.Reason is { } why
                ? ParserExecutableIdentity.ReuseOff(why, "Assessment") : "the parser version is unavailable");
            var expected = ApprovedExpectationsDigest.Compute(ApprovedMorphologyReader.Read(cache,
                ApprovedMorphologyReader.FormsOf(scope.ParsedWords)));
            var primaryKind = PrimaryKind(scope.Collect);
            var bound = new BeforeAssessmentBindingRepository(database).Find(baseline.SemanticIdentity, primaryKind);
            var candidates = assessments.ListRecentBaselineHeaders(primaryKind, 50).ToList();
            if (bound is not null && assessments.GetHeader(bound) is { } promoted)
            {
                candidates.RemoveAll(item => item.AssessmentId == bound);
                candidates.Insert(0, promoted);
            }
            var any = false;
            string? retried = null;
            foreach (var record in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.Assessor != PanGlossAssessor.AssessorName) continue;
                var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions());
                var isBound = record.AssessmentId == bound;
                var otherSave = !isBound && !baseline.HasSameSemanticIdentity(token);
                if (otherSave && earlierSave?.SameGrammar(record, token, baseline, cancellationToken) != true) continue;
                any = true;
                // A stopped-word retry is a by-product of the record it retries; its refusal is not the story.
                if (record.Invocation?.StoppedWordRetry is { SecondPassWorkLimit: null })
                {
                    retried = "a stored word timed out or was capped and was retried";
                    continue;
                }
                if (!SecondPassAgrees(record.Invocation, scope.SecondPass))
                {
                    retried = "a stored word was measured again under a different second-pass work limit";
                    continue;
                }
                var why = HeaderRefusal(record, parserHash, version, cache, scope, expected, selection);
                if (why is not null)
                {
                    if (isBound || closest is null) closest = (isBound ? "bound before-evidence " : "newest evidence ") + why;
                    continue;
                }
                var invocation = record.Invocation!;
                var stored = ScopeCodec.ReadTrial(record.ScopeJson, "reuse");
                var collected = stored.Collect.Count == 0
                    ? new[] { AssessmentKind.Coverage, AssessmentKind.Correctness }
                    : stored.Collect;
                if (!stored.Words.SequenceEqual(scope.WordForms, StringComparer.Ordinal) ||
                    !collected.ToHashSet().SetEquals(scope.Collect))
                {
                    closest ??= "the stored scope differs";
                    continue;
                }
                if (!EvidenceIntact(record, invocation))
                {
                    if (isBound || closest is null) closest = "a stored evidence file is missing or changed";
                    continue;
                }
                var detail = assessments.ReadWordReuseFacts(record.AssessmentId);
                if (detail is null || detail.Count != scope.ParsedWords.Count ||
                    detail.AnyIncomplete || !detail.Words.SetEquals(scope.ParsedWords))
                {
                    if (isBound || closest is null) closest = "a stored word timed out, was capped or is missing";
                    continue;
                }
                string? separateCorrectness = null;
                if (scope.Collect.Contains(AssessmentKind.Correctness))
                {
                    if (record.Kind == AssessmentKinds.Correctness)
                    {
                        if (detail.AnyMissingCorrectness) continue;
                    }
                    else
                    {
                        var sibling = assessments.ListByInvocationAndKind(invocation.InvocationId, AssessmentKinds.Correctness)
                            .FirstOrDefault(item => item.Selection.Sha256 == selection.Sha256 &&
                                item.Selection.Words.SequenceEqual(selection.Words, StringComparer.Ordinal));
                        if (sibling is null) continue;
                        var correctness = assessments.ReadWordReuseFacts(sibling.AssessmentId);
                        if (correctness is null || correctness.Count != scope.ParsedWords.Count ||
                            correctness.AnyMissingCorrectness || correctness.AnyIncomplete ||
                            !correctness.Words.SetEquals(scope.ParsedWords))
                            continue;
                        if (assessments.WordSetOwnerOf(sibling.AssessmentId) != assessments.WordSetOwnerOf(record.AssessmentId))
                            separateCorrectness = sibling.AssessmentId;
                    }
                }
                if (otherSave && (!earlierSave!.SameOpinions(assessments, record.AssessmentId, baseline, cache) ||
                    separateCorrectness is not null && !earlierSave.SameOpinions(assessments, separateCorrectness, baseline, cache)))
                {
                    closest ??= "the opinions on some of its words have changed since";
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                return new(record.AssessmentId, null);
            }
            if (!any) closest = "no earlier before-evidence for this grammar";
            else closest ??= retried;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or KeyNotFoundException or ReportRefusalException or
            AssessmentExpiredException)
        {
            return new(null, "stored evidence could not be read");
        }
        return new(null, closest ?? "no earlier evidence matched");
    }

    /// <summary>Earlier evidence that serves some of a Trial's before words, so only the rest need parsing.</summary>
    /// <param name="AssessmentIds">The earlier assessments (Coverage and its same-run kinds) that serve the words.</param>
    /// <param name="ServedWords">The parsed word rows (wordforms and their lowercase forms) the evidence serves.</param>
    internal sealed record PartialReuse(IReadOnlyList<string> AssessmentIds, IReadOnlySet<string> ServedWords);

    /// <summary>
    /// Finds earlier evidence that serves part or all of the requested words when no single stored run matches the exact
    /// list. A run qualifies under the same rules as <see cref="Find"/> (same grammar identity or Apply-bound, parser
    /// bytes and version, export format, expectations, work limit, a time limit that serves, intact evidence files)
    /// except that its word list may differ. A word is served only when a qualifying run holds it complete in every
    /// collected kind, so a word that timed out, was capped or is absent is parsed afresh. When a single qualifying run
    /// covers every requested word it is returned directly (Apply-bound first, then newest); otherwise qualifying runs
    /// are greedily combined by largest newly-covered word count so residual parsing covers only truly uncovered words.
    /// </summary>
    internal static PartialReuse? FindPartial(MotifDatabase database, AssessmentRepository assessments, BaselineToken baseline,
        AssessmentScope.Words scope, LcmCache cache, string parserPath, CancellationToken cancellationToken,
        EarlierSave? earlierSave = null)
    {
        try
        {
            var parserHash = BatchInvocationEvidence.DigestFile(parserPath);
            var version = ParserExecutableIdentity.CheckVersion(parserPath, fresh: true).Version;
            if (version == "unavailable") return null;
            var primaryKind = PrimaryKind(scope.Collect);
            var bound = new BeforeAssessmentBindingRepository(database).Find(baseline.SemanticIdentity, primaryKind);
            var candidates = assessments.ListRecentBaselineHeaders(primaryKind, 50).ToList();
            if (bound is not null && assessments.GetHeader(bound) is { } promoted)
            {
                candidates.RemoveAll(item => item.AssessmentId == bound);
                candidates.Insert(0, promoted);
            }
            var wanted = scope.ParsedWords.ToHashSet(StringComparer.Ordinal);
            if (wanted.Count == 0) return null;
            var qualified = new List<(IReadOnlyList<string> Ids, HashSet<string> Served, bool IsBound)>();
            foreach (var record in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.Assessor != PanGlossAssessor.AssessorName) continue;
                var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions());
                var otherSave = record.AssessmentId != bound && !baseline.HasSameSemanticIdentity(token);
                if (otherSave && earlierSave?.SameGrammar(record, token, baseline, cancellationToken) != true) continue;
                if (record.Invocation?.StoppedWordRetry is { SecondPassWorkLimit: null } ||
                    !SecondPassAgrees(record.Invocation, scope.SecondPass)) continue;
                if (HeaderRefusal(record, parserHash, version, cache, scope, null, null) is not null) continue;
                var stored = ScopeCodec.ReadTrial(record.ScopeJson, "reuse");
                var collected = stored.Collect.Count == 0
                    ? new[] { AssessmentKind.Coverage, AssessmentKind.Correctness }
                    : stored.Collect;
                if (!collected.ToHashSet().SetEquals(scope.Collect)) continue;
                var invocation = record.Invocation!;
                if (!EvidenceIntact(record, invocation)) continue;
                var detail = assessments.ReadWordReuseFacts(record.AssessmentId, wanted);
                if (detail is null) continue;
                // The stored digest covers the run's own rows, so the current approvals are read over those same words.
                if (scope.Collect.Contains(AssessmentKind.Correctness) && invocation.ApprovedExpectationsSha256 !=
                    ApprovedExpectationsDigest.Compute(ApprovedMorphologyReader.Read(cache,
                        ApprovedMorphologyReader.FormsOf(detail.Words))))
                    continue;
                var served = detail.CompleteWords!;
                var ids = new List<string> { record.AssessmentId };
                string? separateCorrectness = null;
                if (scope.Collect.Contains(AssessmentKind.Correctness))
                {
                    if (record.Kind == AssessmentKinds.Correctness)
                    {
                        served.IntersectWith(detail.CompleteWithCorrectnessWords!);
                    }
                    else
                    {
                        var sibling = assessments.ListByInvocationAndKind(invocation.InvocationId, AssessmentKinds.Correctness)
                            .FirstOrDefault(item => item.Selection.Sha256 == record.Selection.Sha256);
                        if (sibling is null) continue;
                        if (assessments.WordSetOwnerOf(sibling.AssessmentId) == assessments.WordSetOwnerOf(record.AssessmentId))
                        {
                            served.IntersectWith(detail.CompleteWithCorrectnessWords!);
                        }
                        else
                        {
                            var correct = assessments.ReadWordReuseFacts(sibling.AssessmentId, wanted);
                            if (correct is null) continue;
                            served.IntersectWith(correct.CompleteWithCorrectnessWords!);
                            separateCorrectness = sibling.AssessmentId;
                        }
                        ids.Add(sibling.AssessmentId);
                    }
                }
                if (served.Count == 0 ||
                    otherSave && (!earlierSave!.SameOpinions(assessments, record.AssessmentId, baseline, cache) ||
                        separateCorrectness is not null && !earlierSave.SameOpinions(assessments, separateCorrectness, baseline, cache))) continue;
                if (served.Count == wanted.Count && (record.AssessmentId == bound || !qualified.Any(item => item.IsBound)))
                    return new PartialReuse(ids, served);
                qualified.Add((ids, served, record.AssessmentId == bound));
            }
            if (qualified.Count == 0) return null;
            var uncovered = new HashSet<string>(wanted, StringComparer.Ordinal);
            var unionServed = new HashSet<string>(StringComparer.Ordinal);
            var chosenIds = new List<string>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var used = new bool[qualified.Count];
            // Apply-bound rows take precedence over any older run for the words they cover.
            for (var i = 0; i < qualified.Count && uncovered.Count > 0; i++)
            {
                if (!qualified[i].IsBound) continue;
                used[i] = true;
                var picked = qualified[i];
                var gained = false;
                foreach (var word in picked.Served)
                {
                    if (uncovered.Remove(word))
                    {
                        unionServed.Add(word);
                        gained = true;
                    }
                }
                if (gained)
                    foreach (var id in picked.Ids)
                        if (seenIds.Add(id)) chosenIds.Add(id);
            }
            while (uncovered.Count > 0)
            {
                var bestIndex = -1;
                var bestGain = 0;
                for (var i = 0; i < qualified.Count; i++)
                {
                    if (used[i]) continue;
                    var gain = 0;
                    foreach (var word in qualified[i].Served)
                        if (uncovered.Contains(word)) gain++;
                    if (gain > bestGain)
                    {
                        bestGain = gain;
                        bestIndex = i;
                    }
                }
                if (bestIndex < 0) break;
                used[bestIndex] = true;
                var picked = qualified[bestIndex];
                foreach (var word in picked.Served)
                {
                    uncovered.Remove(word);
                    unionServed.Add(word);
                }
                foreach (var id in picked.Ids)
                    if (seenIds.Add(id)) chosenIds.Add(id);
            }
            return unionServed.Count == 0 ? null : new PartialReuse(chosenIds, unionServed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or KeyNotFoundException or ReportRefusalException or
            AssessmentExpiredException)
        {
            return null;
        }
    }

    private static bool EvidenceIntact(AssessmentRecord record, BatchInvocationEvidence invocation) =>
        record.ProposalId is not null &&
        invocation.SourcePath is null && invocation.WordsPath is null &&
        invocation.TsvPath is null && invocation.StandardErrorPath is null &&
        invocation.AnalysesPath is null && invocation.ImportedSnapshotPath is null &&
        invocation.ImportedSnapshotSha256 is null
            ? string.Equals(record.GrammarSourceSha256, invocation.SourceBytesSha256, StringComparison.Ordinal)
            : EvidenceIntact(invocation);

    private static bool EvidenceIntact(BatchInvocationEvidence invocation) =>
        MatchesSource(invocation.SourcePath, invocation.SourceBytesSha256) &&
        Matches(invocation.WordsPath, invocation.WordsSha256) &&
        Matches(invocation.TsvPath, invocation.TsvSha256) &&
        Matches(invocation.StandardErrorPath, invocation.StandardErrorSha256) &&
        Matches(invocation.AnalysesPath, invocation.AnalysesSha256) &&
        (invocation.ImportedSnapshotPath is null) == (invocation.ImportedSnapshotSha256 is null) &&
        (invocation.ImportedSnapshotPath is null || Matches(invocation.ImportedSnapshotPath, invocation.ImportedSnapshotSha256));

    /// <summary>Why the header alone rules a candidate out; null when it qualifies.</summary>
    private static string? HeaderRefusal(AssessmentRecord record, string parserHash, string version, LcmCache cache,
        AssessmentScope.Words scope, string? expected, Selection? selection)
    {
        var invocation = record.Invocation;
        if (invocation is null) return "has no recorded invocation";
        if (invocation.ExecutableBytesSha256 != parserHash || invocation.ExecutableVersion != version)
            return "was parsed by a different parser";
        if (invocation.GrammarExportFormat is null ||
            invocation.GrammarExportFormat != GrammarExportFormats.ForPath(cache.ProjectId.Path))
            return "used a different grammar export format";
        if (expected is not null && scope.Collect.Contains(AssessmentKind.Correctness) &&
            invocation.ApprovedExpectationsSha256 != expected)
            return "used different approved expectations";
        if (invocation.PerWordParserWorkLimit != scope.PerWordParserWorkLimit)
            return "used a different parser work limit";
        if (!ParserTimeLimitRule.StoredServes(invocation.PerWordTimeoutMs,
                scope.PerWordLimit is { } wordLimit ? (int)wordLimit.TotalMilliseconds : null, []))
            return $"used a per-word time limit of {invocation.PerWordTimeoutMs?.ToString() ?? "none"} ms, which is not " +
                $"within the current {(scope.PerWordLimit is { } limit ? (int)limit.TotalMilliseconds + " ms" : "none")}";
        return selection is not null && (!record.Selection.HashMatchesStoredWords() ||
            record.Selection.Sha256 != selection.Sha256 ||
            !record.Selection.Words.SequenceEqual(selection.Words, StringComparer.Ordinal))
            ? "covers a different word list" : null;
    }

    private static bool MatchesSource(string? path, string? digest) =>
        !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(digest) && File.Exists(path) &&
        BatchInvocationEvidence.DigestSource(path) == digest;

    private static bool Matches(string? path, string? digest) =>
        !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(digest) &&
        BatchInvocationEvidence.DigestFile(path) == digest;
}
