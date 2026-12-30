using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.HumanJudgments;

namespace SIL.Motif.Worker.Parsimony;

/// <summary>The two saved grammars a Trial compares, each with the rulings it holds.</summary>
internal sealed record TrialParsimonySides(string BaselineFwDataPath, BaselineToken Baseline,
    HumanJudgmentLineageProjection SavedRulings, string CandidateFwDataPath,
    HumanJudgmentLineageProjection CandidateRulings);

/// <summary>The comparison, and the candidate's rows for <c>query forms</c> when its facts were written.</summary>
internal sealed record TrialParsimonyResult(TrialParsimony Comparison, QuerySnapshotStore.Stored? QueryRows);

/// <summary>
/// Compares a Trial's candidate with the Baseline's kept summary, in process. It is advisory: whatever stops it is
/// reported as not available, and only cancellation reaches the Trial.
/// </summary>
internal sealed class TrialParsimonyRun(IPanGlossInvoker invoker, string parserPath,
    ParsimonySummaryCache? summaryCache = null)
{
    private const int NamedInWarning = 3;

    public async Task<TrialParsimonyResult> RunAsync(string trialJobId, TrialParsimonySides sides,
        long sourceWriteTicks, CancellationToken cancellationToken,
        PrefetchedParsimonyFacts? prefetchedCandidateFacts = null,
        bool candidateGrammarUnchanged = false)
    {
        QuerySnapshotStore.Stored? rows = null;
        try
        {
            var saved = await BaselineParsimonyFile.ReadOrRunAsync(invoker, parserPath, new ParsimonySummaryRequest(
                sides.BaselineFwDataPath, sides.Baseline, sides.SavedRulings, Automatic: true,
                ParserPath: parserPath, Cache: summaryCache), cancellationToken)
                .ConfigureAwait(false);
            // Whatever stopped the saved side would stop the candidate too, after the same wait.
            if (saved.Failure is { } failure) return new TrialParsimonyResult(NotAvailable(Why(failure)), null);
            ParsimonySummaryResult candidate;
            if (candidateGrammarUnchanged && saved.Summary is not null && SameRulings(sides.SavedRulings, sides.CandidateRulings))
            {
                candidate = saved;
            }
            else
            {
                candidate = await ParsimonySummaryRunner.RunAsync(invoker, new ParsimonySummaryRequest(
                    sides.CandidateFwDataPath, sides.Baseline, sides.CandidateRulings, Automatic: true,
                    Known: saved.Summary?.Checks.ToDictionary(check => check.MeasureId,
                        IReadOnlySet<string> (check) => check.Findings.Select(finding => finding.FindingId)
                            .ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal),
                    OnFacts: (facts, fingerprint) => rows = QueryRows(trialJobId, facts, fingerprint, sourceWriteTicks),
                    ParserPath: parserPath, Cache: summaryCache, PrefetchedFacts: prefetchedCandidateFacts),
                    cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var reason = (candidate.Failure is { } stopped ? Why(stopped) : null) ??
                saved.Summary?.NotCheckedReason ?? candidate.Summary?.NotCheckedReason;
            var comparison = reason is null
                ? Compare(saved.Summary!, candidate.Summary!)
                : NotAvailable(reason);
            return new TrialParsimonyResult(comparison, rows);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new TrialParsimonyResult(NotAvailable(exception.Message), rows);
        }
    }

    internal static bool SameRulings(HumanJudgmentLineageProjection? saved,
        HumanJudgmentLineageProjection? candidate)
    {
        if (saved is null || candidate is null) return false;
        if (!StringComparer.Ordinal.Equals(saved.ProjectId, candidate.ProjectId) ||
            !StringComparer.Ordinal.Equals(saved.Capability, candidate.Capability) ||
            !StringComparer.Ordinal.Equals(saved.CapabilityMessage, candidate.CapabilityMessage) ||
            !StringComparer.Ordinal.Equals(saved.SnapshotDigest, candidate.SnapshotDigest) ||
            !StringComparer.Ordinal.Equals(saved.Digest, candidate.Digest) ||
            saved.Revisions.Count != candidate.Revisions.Count ||
            saved.Unavailable.Count != candidate.Unavailable.Count)
            return false;

        for (var i = 0; i < saved.Revisions.Count; i++)
        {
            var left = saved.Revisions[i];
            var right = candidate.Revisions[i];
            if (!StringComparer.Ordinal.Equals(left.RecordId, right.RecordId) ||
                !StringComparer.Ordinal.Equals(left.RevisionId, right.RevisionId) ||
                !StringComparer.Ordinal.Equals(left.RecordTitle, right.RecordTitle))
                return false;
        }

        for (var i = 0; i < saved.Unavailable.Count; i++)
        {
            var left = saved.Unavailable[i];
            var right = candidate.Unavailable[i];
            if (!StringComparer.Ordinal.Equals(left.RecordId, right.RecordId) ||
                !StringComparer.Ordinal.Equals(left.VisibleId, right.VisibleId) ||
                !StringComparer.Ordinal.Equals(left.RecordTitle, right.RecordTitle))
                return false;
        }

        return true;
    }

    private static string Why(PanGlossOutcome failure) =>
        failure is PanGlossOutcome.Unavailable { SlotsBusy: true } ? "parser busy: " + failure.Message : failure.Message;

    internal static TrialParsimony NotAvailable(string reason) =>
        new(reason, [], [$"Parsimony not available: {reason}"]);

    private static QuerySnapshotStore.Stored? QueryRows(string trialJobId, string facts, string fingerprint,
        long sourceWriteTicks)
    {
        try
        {
            var writingSystem = QueryFactsReader.DefaultWritingSystem(facts);
            return new QuerySnapshotStore.Stored(trialJobId, fingerprint, "", writingSystem,
                QueryFactsReader.Read(facts, writingSystem), sourceWriteTicks);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal static TrialParsimony Compare(ParsimonySummary saved, ParsimonySummary candidate)
    {
        var checks = new List<TrialParsimonyCheck>();
        var warnings = new List<string>();
        var before = saved.Checks.ToDictionary(check => check.MeasureId, StringComparer.Ordinal);
        foreach (var after in candidate.Checks)
        {
            var was = before.GetValueOrDefault(after.MeasureId);
            var limitation = was is null ? "parsimony-pair-missing"
                : was.Status != ParsimonyMeasureStatus.Computed || after.Status != ParsimonyMeasureStatus.Computed
                    ? "parsimony-detector-incomplete"
                    : was.Unit != after.Unit ? "parsimony-universe-changed" : null;
            var old = was?.Findings.ToDictionary(item => item.FindingId, item => item.EvidenceDigest,
                StringComparer.Ordinal) ?? [];
            var current = after.Findings.ToDictionary(item => item.FindingId, item => item.EvidenceDigest,
                StringComparer.Ordinal);
            var names = after.First.ToDictionary(item => item.FindingId, item => item.Name, StringComparer.Ordinal);
            TrialParsimonyFinding[] Changes(IEnumerable<KeyValuePair<string, string>> from) =>
                limitation is not null ? [] : from.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new TrialParsimonyFinding(pair.Key, pair.Value, names.GetValueOrDefault(pair.Key)))
                    .ToArray();
            var added = Changes(current.Where(pair => !old.ContainsKey(pair.Key)));
            var removed = Changes(old.Where(pair => !current.ContainsKey(pair.Key)));
            var changed = Changes(current.Where(pair => old.TryGetValue(pair.Key, out var digest) &&
                digest != pair.Value));
            var unchanged = Changes(current.Where(pair => old.TryGetValue(pair.Key, out var digest) &&
                digest == pair.Value));
            checks.Add(new TrialParsimonyCheck(after.MeasureId, after.Unit, after.Tier, after.Status, was?.Count,
                after.Count, after.Limit, after.OverLimit, limitation, added, removed, changed, unchanged));

            if (after.Count is { } now && was?.Count is { } then && now > then)
            {
                var named = added.Select(item => item.Name).Concat(limitation is null ? []
                        : after.First.Where(item => !old.ContainsKey(item.FindingId)).Select(item => item.Name))
                    .Where(name => name is not null).Take(NamedInWarning).ToArray();
                warnings.Add($"Parsimony {after.MeasureId}: {then} -> {now} {after.Unit} (limit {after.Limit})" +
                    (limitation is null ? "" : ", from a partial check") +
                    (named.Length == 0 ? "." : $". New: {string.Join("; ", named)}."));
            }
        }
        if (checks.Count(check => check.Limitation is not null) is var uncompared and > 0)
            warnings.Add($"Parsimony: {uncompared} of {checks.Count} checks could not be compared.");
        return new TrialParsimony(null, checks, warnings);
    }
}
