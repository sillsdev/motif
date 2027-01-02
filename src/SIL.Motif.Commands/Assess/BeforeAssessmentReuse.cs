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

    internal static string PrimaryKind(IReadOnlyList<AssessmentKind> collect) =>
        AssessPlanner.PrimaryKind(collect);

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
            var parserHash = ListedStemGuesses.ParserKeyFor(database.Project.FullFwDataPath, parserPath);
            var assessments = new AssessmentRepository(database);
            // Longest limit first so a newer standalone run can serve alongside a shorter bound one; bound runs win ties.
            var (bound, candidates) = BoundFirst(database, assessments, baseline, storedKind, longestLimitFirst: true);
            foreach (var record in candidates)
            {
                if (record.Assessor != PanGlossAssessor.AssessorName) continue;
                var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions());
                var isBound = bound.Contains(record.AssessmentId);
                var sameBaseline = baseline.HasSameSemanticIdentity(token);
                if (!isBound && !sameBaseline) continue;
                var storedCollect = collect is null ? [] : ScopeCodec.ReadTrial(record.ScopeJson, "reuse").Collect;
                var invocation = record.Invocation;
                var candidate = new SafetyNetCandidate(
                    record.AssessmentId,
                    isBound,
                    sameBaseline,
                    record.Assessor,
                    record.SavedUtc,
                    storedCollect,
                    invocation?.ExecutableBytesSha256,
                    invocation?.PerWordParserWorkLimit,
                    invocation?.PerWordTimeoutMs,
                    invocation?.StoppedWordRetry is { SecondPassWorkLimit: null });
                if (!AssessPlanner.MatchesSafetyNet(candidate, current.TotalMilliseconds, limits.PerWordParserWorkLimit,
                        parserHash, collect, PanGlossAssessor.AssessorName))
                    continue;
                return new AdoptedSafetyNet(
                    limits with { PerWordLimit = TimeSpan.FromMilliseconds(candidate.PerWordTimeoutMs!.Value) },
                    AssessPlanner.SafetyNetDetail(candidate));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or KeyNotFoundException or ReportRefusalException)
        {
            return kept;
        }
        return kept;
    }

    // A record that measured words again serves only a run with the same second-pass limit.
    private static bool SecondPassAgrees(BatchInvocationEvidence? invocation, TrialLimits? requested) =>
        StoredParseRules.SecondPassAgrees(invocation?.SecondPassWorkLimit, requested);

    /// <summary>The earlier evidence that serves a Trial's before-parse, or why the closest candidate did not.</summary>
    /// <param name="AssessmentId">The reusable assessment, or null when the words must be parsed.</param>
    /// <param name="Refusal">Why the closest candidate was refused; null when reuse succeeded.</param>
    internal sealed record ReuseDecision(string? AssessmentId, string? Refusal);

    /// <summary>
    /// Finds earlier evidence that serves this measurement. Precedence: the before-assessments the last Apply bound to this
    /// Baseline are tried first, then the newest baseline headers; a newer header never displaces a valid bound one. Every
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
            var parserHash = ListedStemGuesses.ParserKeyFor(database.Project.FullFwDataPath, parserPath);
            var check = ParserExecutableIdentity.CheckVersion(parserPath, fresh: true);
            var version = check.Version;
            if (version == "unavailable") return new(null, check.Reason is { } why
                ? ParserExecutableIdentity.ReuseOff(why, "Assessment") : "the parser version is unavailable");
            var approved = ApprovedMorphologyReader.Read(cache, ApprovedMorphologyReader.FormsOf(scope.ParsedWords));
            var digest = ApprovedExpectationsDigest.Compute(approved);
            var primaryKind = PrimaryKind(scope.Collect);
            var (bound, candidates) = BoundFirst(database, assessments, baseline, primaryKind);
            candidates = MeasuredHereFirst(candidates, baseline);
            var rejected = RejectedBeforeRuns.Read(database, baseline.SemanticIdentity);
            var newerHere = false;
            var any = false;
            string? retried = null;
            foreach (var record in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.Assessor != PanGlossAssessor.AssessorName) continue;
                var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions());
                var isBound = bound.Contains(record.AssessmentId);
                var otherSave = !isBound && !baseline.HasSameSemanticIdentity(token);
                if (otherSave && earlierSave?.SameGrammar(record, token, baseline, cancellationToken) != true) continue;
                any = true;
                if (record.Invocation is { } marked && rejected.Contains(marked.InvocationId))
                {
                    retried = "a stored row of it disagreed with a fresh parse";
                    continue;
                }
                var measuredHere = MeasuredHere(record, baseline);
                // A bound record never stands alone for words this Baseline was measured on since; FindPartial mixes them.
                if (newerHere && !measuredHere)
                    return new(null, "a newer measurement of this Baseline serves some of the words");
                // Judged before the whole-list checks below, which a run over another word list never passes.
                newerHere |= measuredHere &&
                    HeaderRefusal(record, parserHash, version, cache, scope, null, null) is null &&
                    AssessPlanner.CollectMatchesExact(ScopeCodec.ReadTrial(record.ScopeJson, "reuse").Collect, scope.Collect) &&
                    assessments.ReadWordReuseFacts(record.AssessmentId)?.Words.Overlaps(scope.ParsedWords) == true;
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
                var stamped = record.Invocation?.ApprovedExpectationsSha256;
                var expected = ApprovedExpectationsDigest.Matches(stamped, approved) ? stamped : digest;
                var why = HeaderRefusal(record, parserHash, version, cache, scope, expected, selection);
                if (why is not null)
                {
                    if (isBound || closest is null) closest = (isBound ? "bound before-evidence " : "newest evidence ") + why + Named(record);
                    continue;
                }
                var invocation = record.Invocation!;
                var stored = ScopeCodec.ReadTrial(record.ScopeJson, "reuse");
                if (!stored.Words.SequenceEqual(scope.WordForms, StringComparer.Ordinal) ||
                    !AssessPlanner.CollectMatchesExact(stored.Collect, scope.Collect))
                {
                    closest ??= "the stored scope differs" + Named(record);
                    continue;
                }
                if (!EvidenceIntact(record, invocation))
                {
                    if (isBound || closest is null) closest = "a stored evidence file is missing or changed" + Named(record);
                    continue;
                }
                var detail = assessments.ReadWordReuseFacts(record.AssessmentId);
                if (detail is null || detail.Count != scope.ParsedWords.Count ||
                    detail.AnyIncomplete || !detail.Words.SetEquals(scope.ParsedWords))
                {
                    if (isBound || closest is null) closest = "a stored word timed out, was capped or is missing" + Named(record);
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
                    closest ??= "the opinions on some of its words have changed since" + Named(record);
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

    private static string Named(AssessmentRecord record) => $" ({record.AssessmentId})";

    /// <summary>Whether a refusal from <see cref="Find"/> is about a run that was kept, not about there being none.</summary>
    internal static bool RefusesAKeptRun(string refusal) => !refusal.StartsWith("no earlier", StringComparison.Ordinal);

    /// <summary>Earlier evidence that serves some of a Trial's before words, so only the rest need parsing.</summary>
    /// <param name="AssessmentIds">The earlier assessments (Coverage and its same-run kinds) that serve the words.</param>
    /// <param name="ServedWords">The parsed word rows (wordforms and their lowercase forms) the evidence serves.</param>
    /// <param name="Refusal">Why a qualifying-grammar candidate was refused or skipped wanted words; null when none was.</param>
    internal sealed record PartialReuse(IReadOnlyList<string> AssessmentIds, IReadOnlySet<string> ServedWords,
        string? Refusal = null);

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
        EarlierSave? earlierSave = null, bool morphologyOnly = false, Action<string>? onMiss = null)
    {
        string? closest = null;
        string? refused = null;
        void Reject(string reason) => closest ??= reason;
        void Refuse(string reason)
        {
            Reject(reason);
            refused ??= reason;
        }
        try
        {
            var parserHash = ListedStemGuesses.ParserKeyFor(database.Project.FullFwDataPath, parserPath);
            var version = ParserExecutableIdentity.CheckVersion(parserPath, fresh: true).Version;
            if (version == "unavailable")
            {
                onMiss?.Invoke("parser version unavailable");
                return null;
            }
            var primaryKind = PrimaryKind(scope.Collect);
            var (bound, candidates) = BoundFirst(database, assessments, baseline, primaryKind);
            candidates = MeasuredHereFirst(candidates, baseline);
            var wanted = scope.ParsedWords.ToHashSet(StringComparer.Ordinal);
            if (wanted.Count == 0) return null;
            if (candidates.Count == 0)
            {
                onMiss?.Invoke("no earlier assessment for this baseline");
                return null;
            }
            var rejected = RejectedBeforeRuns.Read(database, baseline.SemanticIdentity);
            var qualified = new List<PartialReuseCandidate>();
            foreach (var record in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.Assessor != PanGlossAssessor.AssessorName) continue;
                var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions());
                var otherSave = !bound.Contains(record.AssessmentId) && !baseline.HasSameSemanticIdentity(token);
                if (otherSave && earlierSave?.SameGrammar(record, token, baseline, cancellationToken) != true)
                {
                    Reject("different baseline save" + Named(record));
                    continue;
                }
                if (HeaderRefusal(record, parserHash, version, cache, scope, null, null, wordByWord: true) is { } headerReason)
                {
                    Refuse(headerReason + Named(record));
                    continue;
                }
                var stored = ScopeCodec.ReadTrial(record.ScopeJson, "reuse");
                if (!morphologyOnly && !AssessPlanner.CollectMatchesExact(stored.Collect, scope.Collect))
                {
                    Refuse("different collect kinds" + Named(record));
                    continue;
                }
                var invocation = record.Invocation!;
                if (rejected.Contains(invocation.InvocationId))
                {
                    Refuse("rejected before run" + Named(record));
                    continue;
                }
                if (!morphologyOnly && !EvidenceIntact(record, invocation))
                {
                    Refuse("sidecar evidence missing or changed" + Named(record));
                    continue;
                }
                var limits = new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit) { SecondPass = scope.SecondPass };
                var detail = assessments.ReadWordReuseFacts(record.AssessmentId, wanted,
                    (elapsed, work) => StoredParseRules.WordServes(invocation, limits, elapsed, work));
                if (detail is null)
                {
                    Refuse("word reuse facts unavailable" + Named(record));
                    continue;
                }
                // Every reader of a before run sees all its rows, so a slower word would outrank its fresh parse.
                if (ParserTimeLimitRule.Shortens(invocation.PerWordTimeoutMs, (int?)scope.PerWordLimit?.TotalMilliseconds) &&
                    detail.Words.Count(wanted.Contains) != detail.CompleteWords!.Count)
                {
                    Refuse("time limit shortened and not all words fit" + Named(record));
                    continue;
                }
                // The stored digest covers the run's own rows, so the current approvals are read over those same words.
                if (!morphologyOnly && scope.Collect.Contains(AssessmentKind.Correctness) && !ApprovedExpectationsDigest.Matches(
                    invocation.ApprovedExpectationsSha256,
                    ApprovedMorphologyReader.Read(cache, ApprovedMorphologyReader.FormsOf(detail.Words))))
                {
                    Refuse("approved expectations changed" + Named(record));
                    continue;
                }
                var served = detail.CompleteWords!;
                var ids = new List<string> { record.AssessmentId };
                string? separateCorrectness = null;
                if (!morphologyOnly && scope.Collect.Contains(AssessmentKind.Correctness))
                {
                    if (record.Kind == AssessmentKinds.Correctness)
                    {
                        served.IntersectWith(detail.CompleteWithCorrectnessWords!);
                    }
                    else
                    {
                        var sibling = assessments.ListByInvocationAndKind(invocation.InvocationId, AssessmentKinds.Correctness)
                            .FirstOrDefault(item => item.Selection.Sha256 == record.Selection.Sha256);
                        if (sibling is null)
                        {
                            Refuse("missing correctness sibling" + Named(record));
                            continue;
                        }
                        if (assessments.WordSetOwnerOf(sibling.AssessmentId) == assessments.WordSetOwnerOf(record.AssessmentId))
                        {
                            served.IntersectWith(detail.CompleteWithCorrectnessWords!);
                        }
                        else
                        {
                            var correct = assessments.ReadWordReuseFacts(sibling.AssessmentId, wanted);
                            if (correct is null)
                            {
                                Refuse("correctness word facts unavailable" + Named(record));
                                continue;
                            }
                            served.IntersectWith(correct.CompleteWithCorrectnessWords!);
                            separateCorrectness = sibling.AssessmentId;
                        }
                        ids.Add(sibling.AssessmentId);
                    }
                }
                if (served.Count == 0)
                {
                    Refuse("no matching words completed" + Named(record));
                    continue;
                }
                if (otherSave && (!earlierSave!.SameOpinions(assessments, record.AssessmentId, baseline, cache) ||
                    separateCorrectness is not null && !earlierSave.SameOpinions(assessments, separateCorrectness, baseline, cache)))
                {
                    Reject("different opinions across saves" + Named(record));
                    continue;
                }
                var skipped = detail.Words.Count(wanted.Contains) - served.Count;
                if (skipped > 0)
                    refused ??= $"{skipped:N0} stored word{(skipped == 1 ? "" : "s")} lacked complete evidence or did not qualify under the current limits" + Named(record);
                // A run measured on this very Baseline leads like a bound one, and ahead of it.
                var isBound = bound.Contains(record.AssessmentId) || MeasuredHere(record, baseline);
                // A run that covers everything stands alone only when no newer bound run serves any word.
                if (served.Count == wanted.Count && !qualified.Any(item => item.IsBound))
                    return new PartialReuse(ids, served);
                qualified.Add(new PartialReuseCandidate(ids, served, isBound));
            }
            var selected = AssessPlanner.SelectPartialReuse(wanted, qualified);
            if (selected is null)
            {
                onMiss?.Invoke(closest ?? "no earlier assessment matched");
                return null;
            }
            string? partialRefusal = null;
            if (selected.ServedWords.Count < wanted.Count)
            {
                partialRefusal = refused;
                onMiss?.Invoke($"partial ({selected.ServedWords.Count} of {wanted.Count} forms in store)" +
                    (closest is null ? "" : $"; {closest}"));
            }
            return new PartialReuse(selected.AssessmentIds, selected.ServedWords, partialRefusal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or KeyNotFoundException or ReportRefusalException or
            AssessmentExpiredException)
        {
            onMiss?.Invoke(exception.Message);
            return null;
        }
    }

    // Measured on this very Baseline file, so it outranks carried and bound runs.
    private static bool MeasuredHere(AssessmentRecord record, BaselineToken baseline) =>
        record.ProposalId is null &&
        JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions()) is { } token &&
        baseline.HasSameSemanticIdentity(token) && token.BundleDigest == baseline.BundleDigest;

    private static List<AssessmentRecord> MeasuredHereFirst(List<AssessmentRecord> candidates, BaselineToken baseline) =>
        [.. candidates.OrderByDescending(record => MeasuredHere(record, baseline))];

    /// <summary>The candidate headers, every Apply-bound one before the recent standalone ones.</summary>
    private static (HashSet<string> Bound, List<AssessmentRecord> Candidates) BoundFirst(MotifDatabase database,
        AssessmentRepository assessments, BaselineToken baseline, string kind, bool longestLimitFirst = false)
    {
        IEnumerable<AssessmentRecord> promoted = new BeforeAssessmentBindingRepository(database)
            .FindAll(baseline.SemanticIdentity, kind)
            .Select(assessments.GetHeader)
            .OfType<AssessmentRecord>()
            .ToArray();
        var bound = promoted.Select(record => record.AssessmentId).ToHashSet(StringComparer.Ordinal);
        List<AssessmentRecord> combined = [.. promoted, .. assessments.ListRecentBaselineHeaders(kind, 50)
            .Where(record => !bound.Contains(record.AssessmentId))];
        if (longestLimitFirst)
            combined = [.. combined.OrderByDescending(record => record.Invocation?.PerWordTimeoutMs ?? 0)];
        return (bound, combined);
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
        AssessmentScope.Words scope, string? expected, Selection? selection, bool wordByWord = false) =>
        StoredParseRules.HeaderRefusal(
            record.Invocation is null ? null : ReuseInvocationFacts.Of(record.Invocation),
            parserHash,
            version,
            GrammarExportFormats.ForPath(cache.ProjectId.Path),
            scope.Collect,
            new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit),
            expected,
            record.Selection.Words,
            record.Selection.Sha256,
            selection is null || record.Selection.HashMatchesStoredWords(),
            selection?.Words,
            selection?.Sha256,
            wordByWord);

    private static bool MatchesSource(string? path, string? digest) =>
        !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(digest) && File.Exists(path) &&
        BatchInvocationEvidence.DigestSource(path) == digest;

    private static bool Matches(string? path, string? digest) =>
        !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(digest) &&
        BatchInvocationEvidence.DigestFile(path) == digest;
}
