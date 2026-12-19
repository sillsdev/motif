using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

internal sealed record TrialWitnessPage(
    string JobId,
    string ReportId,
    string? ReportDigest,
    string EvidenceDigest,
    int TotalSubmitted,
    bool ComparisonComplete,
    string? NextCursor,
    IReadOnlyList<TrialWitnessWord> Words);

internal sealed record TrialWitnessWord(
    string CaseKey,
    string? WritingSystemId,
    string SubmittedForm,
    IReadOnlyList<TrialWitnessMembership> Memberships,
    IReadOnlyList<TrialWitnessForm> ExpandedForms,
    TrialWitnessStatus Status,
    string ReasonCode,
    IReadOnlyList<TrialWitnessCause> ParserCauses)
{
    public ExplicitTrialInput? ExplicitInput { get; init; }
}

internal sealed record TrialWitnessMembership(string SetId, string CaseId, string Role);

internal sealed record TrialWitnessForm(
    string Form,
    string FormKey,
    string ExpansionKind,
    TrialWitnessStatus Status,
    string ReasonCode,
    IReadOnlyList<TrialWitnessCause> ParserCauses,
    TrialWitnessSide Before,
    TrialWitnessSide After,
    IReadOnlyList<string> LostReadingIds);

internal sealed record TrialWitnessSide(
    string? Outcome,
    bool Dispatched,
    bool Complete,
    TrialWitnessStatus Status,
    string ReasonCode,
    IReadOnlyList<TrialWitnessCause> ParserCauses,
    IReadOnlyList<TrialWitnessReading> Readings);

internal sealed record TrialWitnessCause(string Code, IReadOnlyList<string> Details);

internal sealed record TrialWitnessReading(
    string Id,
    ReadingSignature Signature,
    ReadingAcceptance Acceptance,
    IReadOnlyList<ReadingAcceptance> MorphemeAcceptance);

[JsonConverter(typeof(JsonStringEnumConverter<TrialWitnessStatus>))]
internal enum TrialWitnessStatus
{
    [JsonStringEnumMemberName("accepted")] Accepted,
    [JsonStringEnumMemberName("skipped")] Skipped,
    [JsonStringEnumMemberName("lost")] Lost,
    [JsonStringEnumMemberName("partial")] Partial,
    [JsonStringEnumMemberName("stopped")] Stopped,
    [JsonStringEnumMemberName("invalid-evidence")] InvalidEvidence,
    [JsonStringEnumMemberName("capped")] Capped,
    [JsonStringEnumMemberName("timeout")] Timeout,
    [JsonStringEnumMemberName("killed")] Killed,
}

/// <summary>Streams witness rows on demand in bounded pages directly from SQLite Assessments and retained review inputs.</summary>
internal sealed class TrialWitnessReader
{
    private readonly AssessmentRepository _assessments;
    private readonly ReviewInputArtifact _artifact;
    private readonly ReviewReportProvenance _provenance;
    private readonly string _jobId;
    private readonly string _reportId;
    private readonly string? _reportDigest;
    private readonly string _evidenceDigest;
    private readonly Dictionary<string, IReadOnlyList<string>> _beforeAssessmentsByWs;
    private readonly Dictionary<string, IReadOnlyList<string>> _afterAssessmentsByWs;
    private readonly HashSet<string> _partitionsWithBeforeDispatch;
    private readonly HashSet<(string? WritingSystem, string Form)> _beforeDispatched;
    private readonly Dictionary<string, TrialReviewObservation> _beforePartial;
    private readonly Dictionary<(string? WritingSystem, string Original), List<string>> _beforeLowercase;
    private readonly Dictionary<(string? WritingSystem, string Original), List<string>> _afterLowercase;

    private TrialWitnessReader(
        AssessmentRepository assessments,
        ReviewInputArtifact artifact,
        ReviewReportProvenance provenance,
        string jobId,
        string reportId,
        string? reportDigest,
        string evidenceDigest,
        Dictionary<string, IReadOnlyList<string>> beforeAssessmentsByWs,
        Dictionary<string, IReadOnlyList<string>> afterAssessmentsByWs,
        HashSet<string> partitionsWithBeforeDispatch,
        HashSet<(string? WritingSystem, string Form)> beforeDispatched,
        Dictionary<string, TrialReviewObservation> beforePartial,
        Dictionary<(string? WritingSystem, string Original), List<string>> beforeLowercase,
        Dictionary<(string? WritingSystem, string Original), List<string>> afterLowercase)
    {
        _assessments = assessments;
        _artifact = artifact;
        _provenance = provenance;
        _jobId = jobId;
        _reportId = reportId;
        _reportDigest = reportDigest;
        _evidenceDigest = evidenceDigest;
        _beforeAssessmentsByWs = beforeAssessmentsByWs;
        _afterAssessmentsByWs = afterAssessmentsByWs;
        _partitionsWithBeforeDispatch = partitionsWithBeforeDispatch;
        _beforeDispatched = beforeDispatched;
        _beforePartial = beforePartial;
        _beforeLowercase = beforeLowercase;
        _afterLowercase = afterLowercase;
    }

    internal static TrialWitnessReader? TryOpen(MotifDatabase database, string jobId, string reportId, string? reportDigest)
    {
        var job = new JobRepository(database).Get(jobId);
        if (job is null) return null;
        var input = TrialJobInput.Parse(job.InputJson);
        if (input.ReviewInputs is not { } reference) return null;
        var stored = new ReviewReportRepository(database).ReadManifest(new ReviewReportId(reportId));
        if (stored?.Provenance is not { } provenance) return null;
        var artifact = ReviewInputArtifacts.Read(database, reference);
        if (artifact.Inputs.Cases.Count != provenance.TotalSubmitted)
            throw new InvalidDataException("Trial input cases count does not match report provenance.");

        var assessments = new AssessmentRepository(database);
        assessments.VerifyChainsAvailable(provenance.BeforeAssessmentIds.Concat(provenance.AfterAssessmentIds));

        var completion = string.IsNullOrWhiteSpace(job.ResultJson)
            ? null
            : TrialJobHandler.TryParseCompletionReview(job.ResultJson);

        var beforeByWs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var beforePartitions = new List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>();
        if (input.ReviewBaselines is { Count: > 0 } baselines)
        {
            foreach (var part in baselines)
            {
                beforeByWs[part.WritingSystemId ?? ""] = part.AssessmentIds;
                beforePartitions.Add((part.WritingSystemId, part.AssessmentIds));
            }
        }
        else if (provenance.BeforeAssessmentIds.Count > 0)
        {
            beforeByWs[""] = provenance.BeforeAssessmentIds;
            beforePartitions.Add((null, provenance.BeforeAssessmentIds));
        }

        var afterByWs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var afterPartitions = new List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>();
        if (completion?.ReviewAfter is { Count: > 0 } afterParts)
        {
            foreach (var part in afterParts)
            {
                afterByWs[part.WritingSystemId ?? ""] = part.AssessmentIds;
                afterPartitions.Add((part.WritingSystemId, part.AssessmentIds));
            }
        }
        else if (provenance.AfterAssessmentIds.Count > 0)
        {
            afterByWs[""] = provenance.AfterAssessmentIds;
            afterPartitions.Add((null, provenance.AfterAssessmentIds));
        }

        var partitionsWithDispatch = new HashSet<string>(StringComparer.Ordinal);
        var beforeDispatched = new HashSet<(string? WritingSystem, string Form)>();
        foreach (var batch in input.ReviewBeforeDispatches ?? [])
        {
            partitionsWithDispatch.Add(batch.WritingSystemId ?? "");
            if (batch.WordList is { } wordList)
                foreach (var form in JobWordLists.Read(database, wordList))
                    beforeDispatched.Add((batch.WritingSystemId, form));
        }

        var beforePartial = new Dictionary<string, TrialReviewObservation>(StringComparer.Ordinal);
        if (input.ReviewBeforePartial is { } partialDigest)
            foreach (var obs in TrialReviewEvidence.ReadBefore(database, partialDigest))
                beforePartial[obs.CaseKey] = obs;

        var beforeLowercase = assessments.ReadLowercaseMappingsByPartition(beforePartitions);
        var afterLowercase = assessments.ReadLowercaseMappingsByPartition(afterPartitions);

        var stampSource = string.Join("\0",
            reportId,
            reportDigest ?? "",
            artifact.Inputs.ScopeDigest,
            string.Join(",", provenance.BeforeAssessmentIds),
            string.Join(",", provenance.AfterAssessmentIds));
        var evidenceDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stampSource)));

        return new TrialWitnessReader(
            assessments,
            artifact,
            provenance,
            jobId,
            reportId,
            reportDigest,
            evidenceDigest,
            beforeByWs,
            afterByWs,
            partitionsWithDispatch,
            beforeDispatched,
            beforePartial,
            beforeLowercase,
            afterLowercase);
    }

    internal TrialWitnessPage ReadPage(int start, int limit)
    {
        var cases = _artifact.Inputs.Cases;
        var pageCases = cases.Skip(start).Take(limit).ToArray();
        var neededByWs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var item in pageCases)
        {
            var wsKey = item.WritingSystemId ?? "";
            if (!neededByWs.TryGetValue(wsKey, out var set)) neededByWs[wsKey] = set = new(StringComparer.Ordinal);
            set.Add(item.Word);
            if (_artifact.BeforeExpansionForms?.TryGetValue(item.CaseKey, out var planned) == true) set.Add(planned);
            if (_beforeLowercase.TryGetValue((item.WritingSystemId, item.Word), out var bList))
                foreach (var form in bList) set.Add(form);
            if (_afterLowercase.TryGetValue((item.WritingSystemId, item.Word), out var aList))
                foreach (var form in aList) set.Add(form);
        }

        var beforeWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
        var afterWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
        foreach (var (wsKey, formsSet) in neededByWs)
        {
            var ws = wsKey.Length == 0 ? null : wsKey;
            if (_beforeAssessmentsByWs.TryGetValue(wsKey, out var bIds))
                foreach (var id in bIds)
                    foreach (var w in _assessments.ReadWords(id, formsSet))
                        if (!beforeWords.TryGetValue((ws, w.Word), out var held) || Outranks(w, held))
                            beforeWords[(ws, w.Word)] = w;

            if (_afterAssessmentsByWs.TryGetValue(wsKey, out var aIds))
                foreach (var id in aIds)
                    foreach (var w in _assessments.ReadWords(id, formsSet))
                        if (!afterWords.TryGetValue((ws, w.Word), out var held) || Outranks(w, held))
                            afterWords[(ws, w.Word)] = w;
        }

        var words = new TrialWitnessWord[pageCases.Length];
        for (var i = 0; i < pageCases.Length; i++)
            words[i] = Project(pageCases[i], beforeWords, afterWords);

        var next = start + words.Length < cases.Count ? (start + words.Length).ToString() : null;
        return new TrialWitnessPage(_jobId, _reportId, _reportDigest, _evidenceDigest, cases.Count,
            _provenance.ComparisonComplete, next, words);
    }

    private TrialWitnessWord Project(
        ReviewPlannedCase item,
        Dictionary<(string? WritingSystem, string Word), AssessedWord> beforeWords,
        Dictionary<(string? WritingSystem, string Word), AssessedWord> afterWords)
    {
        var forms = Forms(item, beforeWords).Select(form => Compare(item, form, beforeWords, afterWords)).ToArray();
        var summary = forms.MaxBy(form => form.Status)!;
        return new TrialWitnessWord(
            item.CaseKey,
            item.WritingSystemId,
            item.ExplicitInput?.SubmittedForm ?? _artifact.SubmittedForms?.GetValueOrDefault(item.CaseKey) ?? item.Word,
            item.Memberships.Select(member => new TrialWitnessMembership(member.SetId, member.CaseId, member.Role)).ToArray(),
            forms,
            summary.Status,
            summary.ReasonCode,
            summary.ParserCauses)
        {
            ExplicitInput = item.ExplicitInput,
        };
    }

    private IEnumerable<string> Forms(
        ReviewPlannedCase item,
        Dictionary<(string? WritingSystem, string Word), AssessedWord> beforeWords)
    {
        var planned = _artifact.BeforeExpansionForms?.GetValueOrDefault(item.CaseKey);
        var matchingBefore = planned is not null && WasBeforeDispatched(item.WritingSystemId, planned, beforeWords)
            ? [planned] : Array.Empty<string>();
        IEnumerable<string> observedBefore = _beforeLowercase.TryGetValue((item.WritingSystemId, item.Word), out var bList)
            ? bList.Where(form => WasBeforeDispatched(item.WritingSystemId, form, beforeWords))
            : [];
        IEnumerable<string> partialBefore = _beforePartial.TryGetValue(item.CaseKey, out var pObs) && pObs.ExpandedForms is { Count: > 0 }
            ? pObs.ExpandedForms.Select(e => e.Word).Where(form => WasBeforeDispatched(item.WritingSystemId, form, beforeWords))
            : [];
        IEnumerable<string> observedAfter = _afterLowercase.TryGetValue((item.WritingSystemId, item.Word), out var aList)
            ? aList
            : [];
        return new[] { item.Word }
            .Concat(matchingBefore)
            .Concat(observedBefore)
            .Concat(partialBefore)
            .Concat(observedAfter)
            .Distinct(StringComparer.Ordinal);
    }

    private bool WasBeforeDispatched(
        string? writingSystem,
        string form,
        Dictionary<(string? WritingSystem, string Word), AssessedWord> beforeWords)
    {
        var wsKey = writingSystem ?? "";
        if (_partitionsWithBeforeDispatch.Contains(wsKey))
            return _beforeDispatched.Contains((writingSystem, form)) ||
                   (beforeWords.TryGetValue((writingSystem, form), out var retained) && retained.Morphology is not null);
        return beforeWords.ContainsKey((writingSystem, form));
    }

    private AssessedWord? ReadBeforeWord(
        ReviewPlannedCase item,
        string form,
        Dictionary<(string? WritingSystem, string Word), AssessedWord> beforeWords)
    {
        AssessedWord? fromPartial = null;
        if (_beforePartial.TryGetValue(item.CaseKey, out var partial))
        {
            if (string.Equals(form, item.Word, StringComparison.Ordinal) && partial.Morphology is not null)
                fromPartial = TrialReviewEvidence.PartialWord(partial.Morphology) with { Outcome = partial.Outcome };
            else if (partial.ExpandedForms?.FirstOrDefault(e => string.Equals(e.Word, form, StringComparison.Ordinal)) is { } exp)
                fromPartial = TrialReviewEvidence.PartialWord(exp) with { LowercaseOf = item.Word };
        }
        beforeWords.TryGetValue((item.WritingSystemId, form), out var fromAssessment);
        if (fromAssessment is null) return fromPartial;
        if (fromPartial is null) return fromAssessment;
        return Outranks(fromPartial, fromAssessment) ? fromPartial : fromAssessment;
    }

    private TrialWitnessForm Compare(
        ReviewPlannedCase item,
        string form,
        Dictionary<(string? WritingSystem, string Word), AssessedWord> beforeWords,
        Dictionary<(string? WritingSystem, string Word), AssessedWord> afterWords)
    {
        var beforeObs = ReadBeforeWord(item, form, beforeWords);
        var beforeDispatched = WasBeforeDispatched(item.WritingSystemId, form, beforeWords) || beforeObs is not null;
        var before = ProjectSide(beforeDispatched ? beforeObs : null, beforeDispatched);

        afterWords.TryGetValue((item.WritingSystemId, form), out var afterObs);
        var after = ProjectSide(afterObs, afterObs is not null);

        var lost = before.Complete && after.Complete ? Lost(before.Readings, after.Readings) : [];
        var (status, reason, causes) = !after.Complete ? (after.Status, after.ReasonCode, after.ParserCauses) :
            !before.Complete ? (TrialWitnessStatus.Partial, "incomplete-comparison", before.ParserCauses) :
            lost.Length > 0 ? (TrialWitnessStatus.Lost, "reading-lost", after.ParserCauses) :
            (after.Status, after.ReasonCode, after.ParserCauses);
        var formKey = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(item.WritingSystemId + "\0" + form)));
        return new(form, formKey, form == item.Word ? "submitted" : "lowercase", status, reason, causes, before, after, lost);
    }

    private static string[] Lost(IReadOnlyList<TrialWitnessReading> before, IReadOnlyList<TrialWitnessReading> after)
    {
        var counts = after.CountBy(item => item.Id, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        var lost = new List<string>();
        foreach (var item in before)
        {
            var count = counts.GetValueOrDefault(item.Id);
            if (count == 0) lost.Add(item.Id);
            else counts[item.Id] = count - 1;
        }
        return lost.ToArray();
    }

    private static bool Outranks(AssessedWord candidate, AssessedWord held) =>
        Complete(candidate).CompareTo(Complete(held)) >= 0;

    private static bool Complete(AssessedWord? row)
    {
        if (row?.Morphology is not { } morphology) return false;
        if (ReviewCaseClassifier.InventoryRejected(morphology, row.Word)) return true;
        return ReviewCaseClassifier.Observe(morphology, row.Word).Complete &&
               row.Outcome is not ("timed-out" or "memory-capped" or "capped" or "killed" or "skipped" or "stopped");
    }

    private static TrialWitnessSide ProjectSide(AssessedWord? row, bool dispatched)
    {
        if (row is null)
            return new(null, dispatched, false, TrialWitnessStatus.Skipped, "not-measured", [], []);

        var morphology = row.Morphology;
        var readings = morphology?.Analyses?.Where(HasMorphemes).Select(ProjectReading).ToArray() ?? [];
        if (ReviewCaseClassifier.InventoryRejected(morphology, row.Word))
            return new(row.Outcome, true, true, TrialWitnessStatus.Skipped, "inventory-rejected",
                [new("inventory-rejected", ReviewCaseClassifier.InvalidDetails(morphology))], []);
        if (Complete(row))
            return readings.Length > 0
                ? new(row.Outcome, true, true, TrialWitnessStatus.Accepted, "parsed", [], readings)
                : new(row.Outcome, true, true, TrialWitnessStatus.Skipped, "no-parse", [], []);

        var (status, reason) = row.Outcome == "killed" ? (TrialWitnessStatus.Killed, "parser-killed") :
            row.Outcome == "timed-out" || morphology?.TimedOut == true ? (TrialWitnessStatus.Timeout, "time-limit") :
            row.Outcome == "memory-capped" ? (TrialWitnessStatus.Capped, "memory-limit") :
            row.Outcome == "capped" || morphology?.Capped == true ? (TrialWitnessStatus.Capped, "work-limit") :
            morphology is { InvalidShape: true } || morphology?.Unavailable?.Count > 0 ?
                (TrialWitnessStatus.InvalidEvidence, "invalid-evidence") :
            morphology?.Refusal is not null || row.Outcome == "stopped" ?
                (TrialWitnessStatus.Stopped, "parser-stopped") :
            row.Outcome == "skipped" ? (TrialWitnessStatus.Skipped, "not-measured") :
            (TrialWitnessStatus.InvalidEvidence, "invalid-evidence");
        var causes = new List<TrialWitnessCause> { new(reason, ReviewCaseClassifier.InvalidDetails(morphology)) };
        if (morphology is { InvalidShape: true }) causes.Add(new("invalid-shape", ["The parser could not segment the word with the phoneme inventory."]));
        if (morphology?.Refusal is { } refusal && refusal.Code != reason)
            causes.Add(new(refusal.Code, [refusal.Reason]));
        return new(row.Outcome, true, false, status, reason, causes, readings);
    }

    private static TrialWitnessReading ProjectReading(ParseAnalysis reading)
    {
        var signature = reading.Signature ?? new ReadingSignatureReader(null).Read(reading);
        var morphs = TrialReviewEvidence.MorphemeAcceptance(reading);
        return new(signature.Id, signature, TrialReviewEvidence.Acceptance(morphs), morphs);
    }

    private static bool HasMorphemes(ParseAnalysis? reading) =>
        reading?.Morphs is { Count: > 0 } && reading.Morphs.All(morph => morph is not null);
}
