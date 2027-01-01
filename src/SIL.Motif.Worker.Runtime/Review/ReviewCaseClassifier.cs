using System.Text;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Compares one case against its frozen reading and whole-word assertions.</summary>
public static class ReviewCaseClassifier
{
    internal const string ReadingIdentityUnavailable = "reading-identity-unavailable";
    internal const string AssertionIdentityUnavailable = "assertion-identity-unavailable";
    internal const string LowercaseUnmeasured = "lowercase-unmeasured";
    internal const string LowercaseAcceptedBefore = "lowercase-accepted-before";
    internal const string NegativePositiveConflict = "negative-positive-conflict";

    /// <summary>Whether memberships or assertions declare that the word should parse or keep a reading.</summary>
    internal static bool HasPositiveExpectation(IReadOnlyList<ReviewMembership> memberships,
        IReadOnlyList<ReviewAssertion> assertions) =>
        assertions.Any(assertion => !assertion.WholeWordNegative && (assertion.Approved || assertion.Eligible)) ||
        memberships.Any(member => CompetingParse.IsGoldRole(member.Role));

    /// <summary>Whether a case belongs to a negative set with no contradicting positive or approved expectation.</summary>
    internal static bool IsNegativeOnly(ReviewCaseDelta item) =>
        item.Memberships.Any(member => member.Role == "negative") &&
        !HasPositiveExpectation(item.Memberships, item.Assertions);

    /// <summary>Returns only observed losses; an unfinished search cannot prove an absence.</summary>
    public static ReviewCaseDelta Compare(ReviewCaseFacts facts) => Compare(facts, null, null);

    /// <summary>Compares the two sides, using each word's stored outcome for what its evidence cannot say.</summary>
    public static ReviewCaseDelta Compare(ReviewCaseFacts facts, string? beforeOutcome, string? afterOutcome)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var keyed = !string.IsNullOrWhiteSpace(facts.CaseKey) && !string.IsNullOrWhiteSpace(facts.WordKey);
        if (!keyed)
            return new ReviewCaseDelta(facts.CaseKey, facts.WordKey, facts.Word, facts.WritingSystemId,
                false, false, false, [], [], facts.Memberships, ["case-identity-unavailable"]);
        // A word without a project identity is still parsed and measured; only assertion matching needs the identity.
        if (!facts.IdentityAvailable) facts = facts with { Assertions = [] };
        // A killed parser's output is not a measurement, however complete it looks.
        if (beforeOutcome == KilledOutcome) facts = facts with { Before = null };
        if (afterOutcome == KilledOutcome) facts = facts with { After = null };
        var before = Observe(facts.Before, facts.Word);
        var after = Observe(facts.After, facts.Word);
        // A grammar that cannot segment a word has no Reading of it, so nothing on that side can be lost.
        var beforeRejected = InventoryRejected(facts.Before, facts.Word);
        var inventoryRejected = InventoryRejected(facts.After, facts.Word);
        var absenceKnown = after.Complete || inventoryRejected;
        var limitations = new List<string>();
        if (!facts.IdentityAvailable) limitations.Add(AssertionIdentityUnavailable);
        if (!before.Complete) limitations.Add("before-incomplete");
        if (!after.Complete) limitations.Add("after-incomplete");
        var readingIdentityAvailable = before.Readings.Concat(after.Readings).All(reading => reading.Signature is not null);
        if (!readingIdentityAvailable) limitations.Add(ReadingIdentityUnavailable);
        if (facts.Assertions.Any(item => item.WholeWordNegative && item.Context is not null && !item.Eligible))
            limitations.Add("negative-context-unavailable");

        var losses = new Dictionary<string, (bool Approved, bool Reference, HashSet<string> Ids)>(StringComparer.Ordinal);
        foreach (var assertion in facts.Assertions.Where(a => a.Eligible && !a.WholeWordNegative))
        {
            if (!assertion.Approved && !facts.Memberships.Any(membership =>
                membership.Role is "reference" or "regression" && membership.ExpectationIds.Contains(assertion.Id)))
            {
                limitations.Add("reference-membership-unavailable");
                continue;
            }
            if (assertion.Morphology is null || !Exact(assertion.Morphology))
            {
                limitations.Add("expectation-identity-unavailable");
                continue;
            }
            var retargeted = facts.Retargeted?.GetValueOrDefault(assertion.Id);
            if (!absenceKnown || !before.Readings.Any(reading => AnalysisMorphologyMatcher.Matches(reading, assertion.Morphology)) ||
                after.Readings.Any(reading => AnalysisMorphologyMatcher.Matches(reading, assertion.Morphology) ||
                    retargeted is not null && AnalysisMorphologyMatcher.Matches(reading, retargeted)))
                continue;
            if (!losses.TryGetValue(assertion.ReadingIdentity, out var loss))
                loss = (false, false, new HashSet<string>(StringComparer.Ordinal));
            loss.Approved |= assertion.Approved;
            loss.Reference |= !assertion.Approved;
            loss.Ids.Add(assertion.Id);
            losses[assertion.ReadingIdentity] = loss;
        }

        var lost = losses.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ReviewReadingLoss(pair.Key, pair.Value.Approved, pair.Value.Reference,
                pair.Value.Ids.Order(StringComparer.Ordinal).ToArray())).ToArray();
        var stoppedParsing = before.Readings.Count > 0 && absenceKnown && after.Readings.Count == 0;
        var approvedLoss = lost.Any(item => item.Approved);
        // A negative word set comes from a list, so membership alone says the word should not parse.
        var negativeMembership = facts.Memberships.Any(item => item.Role == "negative");
        var hasPositiveExpectation = HasPositiveExpectation(facts.Memberships, facts.Assertions);
        if (negativeMembership && hasPositiveExpectation) limitations.Add(NegativePositiveConflict);
        var negativeOnly = negativeMembership && !hasPositiveExpectation;
        // A negative-only word that stops parsing is what the set asks for; a conflict stays a loss.
        var noParse = stoppedParsing && !negativeOnly;
        var newlyRejectedNegative = negativeOnly && stoppedParsing;
        var negative = negativeMembership && (before.Complete || beforeRejected) && before.Readings.Count == 0 && after.Readings.Count > 0;
        var flags = new List<ReviewFlagId>();
        if (noParse || approvedLoss) flags.Add(ReviewFlagId.NewWordFailures);
        if (lost.Length > 0) flags.Add(ReviewFlagId.ConfirmedReadingsLost);
        if (negative) flags.Add(ReviewFlagId.KnownNonwordsNowAccepted);
        return new ReviewCaseDelta(facts.CaseKey, facts.WordKey, facts.Word, facts.WritingSystemId,
            noParse, approvedLoss, negative, lost, flags, facts.Memberships,
            limitations.Distinct(StringComparer.Ordinal).ToArray())
        {
            NewlyRejectedNegative = newlyRejectedNegative,
            Before = SideFacts(facts.Before, beforeOutcome, before, facts.Assertions, beforeRejected),
            After = SideFacts(facts.After, afterOutcome, after, facts.Assertions, inventoryRejected, facts.Retargeted),
            Assertions = facts.Assertions,
            AssertionsCaptured = true,
            Changed = before.Complete && after.Complete && readingIdentityAvailable
                ? !ReadingIds(before.Readings).SequenceEqual(ReadingIds(after.Readings), StringComparer.Ordinal)
                : null,
        };
    }

    private static IEnumerable<string> ReadingIds(IEnumerable<ParseAnalysis> readings) =>
        readings.Select(reading => reading.Signature!.Id).Order(StringComparer.Ordinal);

    internal static ReviewCaseSideFacts SideFacts(ParseWordEvidence? evidence, string? outcome,
        (IReadOnlyList<ParseAnalysis> Readings, bool Complete) observed, IReadOnlyList<ReviewAssertion> assertions, bool inventoryRejected = false,
        IReadOnlyDictionary<string, ApprovedMorphology>? retargeted = null)
    {
        var matched = new List<string>();
        var missing = new List<string>();
        var unknown = new List<string>();
        unknown.AddRange(assertions.Where(a => a.WholeWordNegative && a.Context is not null && !a.Eligible)
            .Select(a => a.Id));
        foreach (var assertion in assertions.Where(a => a.Eligible && !a.WholeWordNegative))
        {
            if (assertion.Morphology is null || !Exact(assertion.Morphology)) { unknown.Add(assertion.Id); continue; }
            var replaced = retargeted?.GetValueOrDefault(assertion.Id);
            if (observed.Readings.Any(reading => AnalysisMorphologyMatcher.Matches(reading, assertion.Morphology) ||
                    replaced is not null && AnalysisMorphologyMatcher.Matches(reading, replaced)))
                matched.Add(assertion.Id);
            else if (observed.Complete || inventoryRejected) missing.Add(assertion.Id);
            else unknown.Add(assertion.Id);
        }
        var reasons = new List<string>();
        if (evidence?.Capped == true) reasons.Add(outcome == "memory-capped" ? "memory-limit" : evidence.DepthCapped ? ParseEnding.Depth : "work-limit");
        if (evidence?.TimedOut == true) reasons.Add("time-limit");
        if (outcome == KilledOutcome) reasons.Add(KilledReason);
        if (evidence is not null && !observed.Complete && reasons.Count == 0) reasons.Add("invalid-evidence");
        var completion = evidence is null ? Completion.NotMeasured : observed.Complete ? Completion.Complete :
            evidence.Capped || evidence.TimedOut ? Completion.Stopped : Completion.Unavailable;
        bool? parsed = observed.Readings.Count > 0 ? true : observed.Complete || inventoryRejected ? false : null;
        return new ReviewCaseSideFacts(completion, parsed, reasons, matched, missing, unknown)
        {
            Outcome = outcome == KilledOutcome ? outcome : null,
            StopDetails = observed.Complete ? null : InvalidDetails(evidence, outcome),
        };
    }

    internal const string KilledOutcome = "killed";

    internal const string KilledReason = "parser-killed";

    internal static IReadOnlyList<string> InvalidDetails(ParseWordEvidence? evidence, string? outcome = null)
    {
        if (evidence is null) return ["No word evidence was recorded."];
        var details = new List<string>();
        if (evidence.Refusal is { } refusal) details.Add(refusal.Code + ": " + refusal.Reason);
        if (evidence.InvalidShape && evidence.Refusal is null)
            details.Add("The parser could not segment the word using the phoneme inventory; no segment detail was recorded.");
        if (evidence.Schema != ParseMorphEvidence.Schema || evidence.SchemaVersion != ParseMorphEvidence.SchemaVersion)
            details.Add($"Unrecognized morphology schema: {evidence.Schema} {evidence.SchemaVersion}");
        if (evidence.ElapsedMs < 0) details.Add("Negative elapsed milliseconds.");
        if (evidence.Attempts < 0) details.Add("Negative attempt count.");
        if (evidence.Capped)
            details.Add(outcome == "memory-capped" ? "The parser reached the word's memory limit." :
                evidence.DepthCapped ? "The parser stopped the word at its compound depth. " + ParseEnding.DepthWayOut :
                "The parser reached the word's work limit.");
        if (evidence.TimedOut) details.Add("The parser reached the word's time limit.");
        details.AddRange(evidence.Unavailable ?? ["Missing unavailable-projection list."]);
        if (evidence.Analyses is null) details.Add("Missing morphology analyses.");
        else
            foreach (var (analysis, index) in evidence.Analyses.Select((analysis, index) => (analysis, index)))
                if (!Exact(analysis)) details.Add("Reading " + index + " lacks nonempty authoritative Form/MSA/InflType GUIDs.");
        if (details.Count == 0) details.Add("The evidence word does not match the requested word in Unicode normalization.");
        return details;
    }

    internal static bool InventoryRejected(ParseWordEvidence? evidence, string word) =>
        evidence is { InvalidShape: true, Refusal: null, Analyses.Count: 0 } &&
        Observe(evidence with { InvalidShape = false }, word).Complete;

    internal static (IReadOnlyList<ParseAnalysis> Readings, bool Complete) Observe(ParseWordEvidence? evidence, string word)
    {
        if (evidence is null || evidence.Schema != ParseMorphEvidence.Schema ||
            evidence.SchemaVersion != ParseMorphEvidence.SchemaVersion || evidence.ElapsedMs < 0 ||
            evidence.Attempts is < 0 || evidence.Word is null || word is null || evidence.Analyses is null || evidence.Unavailable is null ||
            evidence.InvalidShape || evidence.Refusal is not null || evidence.Unavailable.Any(string.IsNullOrWhiteSpace))
            return ([], false);
        try
        {
            if (!string.Equals(word.Normalize(NormalizationForm.FormD), evidence.Word.Normalize(NormalizationForm.FormD), StringComparison.Ordinal))
                return ([], false);
            if (evidence.Analyses.Any(analysis => !Exact(analysis))) return ([], false);
            foreach (var morph in evidence.Analyses.SelectMany(analysis => analysis.Morphs))
                if (morph.GuessedString is not null) _ = morph.GuessedString.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException) { return ([], false); }
        var complete = !evidence.Capped && !evidence.TimedOut && evidence.Unavailable.Count == 0;
        return (evidence.Analyses, complete);
    }

    internal static bool Exact(ParseAnalysis? analysis) => analysis?.Morphs is { Count: > 0 } &&
        analysis.Morphs.All(m => m is not null && Guid.TryParse(m.Form, out var form) && form != Guid.Empty &&
            Guid.TryParse(m.Msa, out var msa) && msa != Guid.Empty &&
            (m.InflType is null || Guid.TryParse(m.InflType, out var infl) && infl != Guid.Empty));

    internal static bool Exact(ApprovedMorphology morphology) => morphology.Morphs is { Count: > 0 } &&
        morphology.Morphs.All(m => m is not null && Guid.TryParse(m.Form, out var form) && form != Guid.Empty &&
            Guid.TryParse(m.Msa, out var msa) && msa != Guid.Empty && ValidForms(m.Forms) &&
            (m.InflType is null || Guid.TryParse(m.InflType, out var infl) && infl != Guid.Empty));
    private static bool ValidForms(IReadOnlyList<string>? forms)
    {
        if (forms is null || forms.Any(form => form is null)) return false;
        try
        {
            foreach (var form in forms) _ = form.Normalize(NormalizationForm.FormD);
            return true;
        }
        catch (ArgumentException) { return false; }
    }
}
