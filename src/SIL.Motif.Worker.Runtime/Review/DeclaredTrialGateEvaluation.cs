using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

internal static class DeclaredTrialGateEvaluation
{
    internal static string? Reason(FrozenReviewInputs inputs, ReviewSummary summary, bool incomplete,
        IReadOnlyCollection<string> unmeasuredForms, IReadOnlyDictionary<string, SortedSet<string>> accepted, IReadOnlySet<string> provingSets, TrialReviewParsimonySnapshot? parsimony) =>
        Evaluate(inputs, summary, incomplete, unmeasuredForms, accepted, provingSets, parsimony).Reason;

    internal static (string? Reason, IReadOnlyList<string> Words) Evaluate(FrozenReviewInputs inputs, ReviewSummary summary, bool incomplete,
        IReadOnlyCollection<string> unmeasuredForms, IReadOnlyDictionary<string, SortedSet<string>> accepted, IReadOnlySet<string> provingSets, TrialReviewParsimonySnapshot? parsimony)
    {
        if (inputs.DeclaredGate is not { } declaration) return (null, []);
        if (declaration.WordSets.Any(pin => !inputs.Sets.Any(set => set.Id == pin.Id &&
                set.SourceDigest == pin.SourceDigest && set.MembershipDigest == pin.MembershipDigest &&
                set.ExpectationDigest == pin.ExpectationDigest) ||
            !inputs.Cases.Any(item => item.Memberships.Any(member => member.SetId == pin.Id))))
            return ("A declared gate word set was omitted or has no captured cases.", []);
        // Listed first: no declared loss excuses a lowercase form nothing measured.
        if (unmeasuredForms.Count > 0)
            return ("The lowercase form of a declared gate word was not measured on both sides (" + unmeasuredForms.Count +
                " word(s): " + string.Join(", ", unmeasuredForms.Take(5)) + (unmeasuredForms.Count > 5 ? ", ..." : "") +
                "). Take the word out of the set if it cannot be measured, " + TrialGateEvaluation.NoLossWaiverRemedy, []);
        if (incomplete) return ("The declared gate word sets were not fully measured on both sides.", []);
        if (accepted.Count > 0)
            return ("A declared negative word set has newly accepted words: " + string.Join("; ", accepted.Select(set =>
                    $"{set.Key} ({set.Value.Count} word(s): {string.Join(", ", set.Value.Take(5))}{(set.Value.Count > 5 ? ", ..." : "")})")) +
                ". Fix the grammar, or take a word that is in fact valid out of the negative set, " +
                TrialGateEvaluation.NoLossWaiverRemedy,
                accepted.Values.SelectMany(words => words).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        var empty = declaration.WordSets.Select(set => set.Id).Where(id => !provingSets.Contains(id)).Order(StringComparer.Ordinal).ToArray();
        if (empty.Length > 0)
            return ("The phoneme inventory rejects every word of a declared gate word set on both sides, so it proves nothing: " +
                string.Join(", ", empty) + ". Add a word the new phoneme inventory can segment, or take the set out of [gate], " +
                TrialGateEvaluation.NoLossWaiverRemedy, []);
        if (summary.Gains?.Gate.Hold == true) return ("The project's declared gain gate holds this Trial.", []);
        return (BlockOnReason(inputs.ParsimonyBlockOn ?? [], parsimony), []);
    }

    /// <summary>Why an opted-in measure holds the Trial: it did not run, or it still reports a finding.</summary>
    internal static string? BlockOnReason(IReadOnlyList<string> blockOn, TrialReviewParsimonySnapshot? parsimony)
    {
        foreach (var id in blockOn)
        {
            // A Trial may have frozen this id while it could block; no measure of that name can hold now.
            if (id == "P-variant-same-shape") continue;
            var measure = parsimony?.Findings.Measures.SingleOrDefault(item => item.MeasureId == id);
            if (measure is null || measure.Limitation is not null)
                return "The opted-in Parsimony measure " + id + " was not measured.";
            if (parsimony!.Rows.Any(item => item.Row is FindingRow finding && finding.MeasureId == id &&
                    finding.Change != FindingChange.Removed))
                return "The opted-in Parsimony measure " + id + " reports a wrong reading.";
        }
        return null;
    }
}
