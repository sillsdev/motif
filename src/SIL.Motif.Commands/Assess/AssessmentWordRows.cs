using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Commands.Assess;

/// <summary>
/// Builds an Assessment's word rows the one way a run and a reopened project both show them: whether each search
/// finished, the sentence that says so, the run's completion summary, and each word's Fix these first priority.
/// <see cref="AssessCommand"/> builds a run's rows here, and <see cref="CurrentEvidenceSnapshot.Assessment"/> builds
/// the stored run's rows here too, so reopening a project never words a word differently from the run that
/// measured it.
/// </summary>
internal static class AssessmentWordRows
{
    private const string ParserWorkLimited = "INCOMPLETE — parsing did not finish (work limit)";
    private const string TimeLimited = "INCOMPLETE — parsing did not finish (time safety net)";

    /// <summary>Whether a word's search stopped at a limit, including when it returned readings first.</summary>
    /// <param name="outcome">The word's stored outcome, such as <c>capped</c> or <c>analysed</c>.</param>
    /// <param name="morphology">The parser's evidence for the word, when it returned any.</param>
    internal static bool IsIncomplete(string outcome, ParseWordEvidence? morphology) =>
        ParseEnding.Of(outcome, morphology).Stopped;

    /// <summary>The sentence a person reads for how one word's search ended.</summary>
    /// <param name="outcome">The word's stored outcome, such as <c>capped</c> or <c>analysed</c>.</param>
    /// <param name="morphology">The parser's evidence for the word, when it returned any.</param>
    internal static string CompletionStatus(string outcome, ParseWordEvidence? morphology) =>
        ParseEnding.Of(outcome, morphology).StoppedBy switch
        {
            ParseEnding.Memory => "INCOMPLETE — the parser reached its memory limit for the word",
            ParseEnding.Depth => "INCOMPLETE — parsing did not finish (" + ParseEnding.DepthCause + "; no limit changes this)",
            ParseEnding.Both => "INCOMPLETE — parsing did not finish (work limit and time safety net)",
            ParseEnding.Work => ParserWorkLimited,
            ParseEnding.Time => TimeLimited,
            _ => ParserRefusals.Of(morphology, outcome)?.Reason ?? "Search completed",
        };

    /// <summary>One word's row from what the parser said of it, before the project's analyses are read.</summary>
    internal static AssessmentWordResult Row(string word, string outcome, int? elapsedMs,
        ParseWordEvidence? morphology, WordCorrectness? correctness) =>
        new(word, outcome, IsIncomplete(outcome, morphology), CompletionStatus(outcome, morphology), elapsedMs)
        {
            Morphology = morphology,
            Correctness = correctness,
        };

    /// <summary>
    /// The row's Fix these first priority, from its standing, its readings' grades and the approved readings the
    /// parser missed; set those on the row before asking.
    /// </summary>
    internal static FixFirstPriority? FixFirst(AssessmentWordResult row) =>
        CompareSemantics.FixFirst(CompareWordFacts.Of(row), row.MissedApproved);

    /// <summary>How many searches completed, stopped at a limit, were refused, or were left not-parsed, with recorded refusal reasons.</summary>
    internal static string CompletionSummary(IReadOnlyCollection<AssessmentWordResult> words)
    {
        var notParsed = words.Count(word => word.Outcome == SIL.Motif.Contract.Query.Readings.ReadingStates.NotParsed);
        var measured = notParsed == 0 ? words : words.Where(word => word.Outcome != SIL.Motif.Contract.Query.Readings.ReadingStates.NotParsed).ToArray();
        var refusals = measured.Select(word => ParserRefusals.Of(word.Morphology, word.Outcome))
            .Where(refusal => refusal is not null).ToArray();
        var summary = CompletionSummary(
            measured.Count(word => !word.IsIncomplete && ParserRefusals.Of(word.Morphology, word.Outcome) is null),
            measured.Count(word => word.IsIncomplete), refusals.Length);
        if (notParsed > 0) summary += $" {notParsed} not parsed.";
        return refusals.Length == 0 ? summary : summary + " " + string.Join(" ",
            refusals.GroupBy(refusal => refusal!.Reason).Select(group =>
                $"{group.Count():N0} {(group.Count() == 1 ? "word" : "words")}: {group.Key}"));
    }

    /// <summary>The same sentence from counts already made, as the project history lists each Assessment.</summary>
    internal static string CompletionSummary(int completedCount, int incompleteCount, int skippedCount)
    {
        var searchNoun = completedCount == 1 ? "search" : "searches";
        return $"{completedCount} {searchNoun} completed; {incompleteCount} incomplete; {skippedCount} refused.";
    }

    /// <summary>One recorded word's row, with the missed approved readings named as the run named them.</summary>
    internal static AssessmentWordResult FromRecorded(AssessedWord word)
    {
        var row = Row(word.Word, word.Outcome, word.ElapsedMs, ExpandRepeatedMorphs(word.Morphology), word.Correctness);
        row = row with
        {
            IsIncomplete = word.IsIncomplete || row.IsIncomplete,
            ReadingGrades = word.ReadingGrades,
            AnalysisComparison = word.AnalysisComparison,
            ProjectStanding = word.ProjectStanding,
            OccurrenceCount = word.OccurrenceCount,
            MissedApproved = word.MissedApproved,
            Attempts = word.Attempts,
            ParserWork = word.ParserWork,
            Origin = word.Origin,
            LowercaseOf = word.LowercaseOf,
        };
        return row with { FixFirst = FixFirst(row) };
    }

    // Expands deduplicated morphs, signatures, and acceptance from a single recorded occurrence list (#2737).
    internal static ParseWordEvidence? ExpandRepeatedMorphs(ParseWordEvidence? morphology)
    {
        if (morphology is null || morphology.Analyses.Count == 0) return morphology;
        ParseAnalysis[]? expanded = null;
        for (var i = 0; i < morphology.Analyses.Count; i++)
        {
            var analysis = morphology.Analyses[i];
            if (ExpandAnalysis(analysis) is not { } updated) continue;
            expanded ??= [.. morphology.Analyses];
            expanded[i] = updated;
        }
        return expanded is null ? morphology : morphology with { Analyses = expanded };
    }

    private static ParseAnalysis? ExpandAnalysis(ParseAnalysis analysis)
    {
        if (analysis.Occurrences is not [var ordered] || ordered.Count <= analysis.Morphs.Count) return null;
        if (ShownMorphs.Repeated(analysis.Morphs.Select(morph => morph.Msa), [ordered.Select(morph => morph.Msa)]).Count == 0)
            return null;
        var indexByMorph = new Dictionary<(string? Form, string? Msa, string? InflType, string? GuessedString), int>();
        var indexByMsa = new Dictionary<(string? Msa, string? InflType, string? GuessedString), int>();
        for (var j = 0; j < analysis.Morphs.Count; j++)
        {
            var morph = analysis.Morphs[j];
            indexByMorph.TryAdd((morph.Form, morph.Msa, morph.InflType, morph.GuessedString), j);
            indexByMsa.TryAdd((morph.Msa, morph.InflType, morph.GuessedString), j);
        }
        var mapped = new int[ordered.Count];
        var differentForm = new string?[ordered.Count];
        for (var j = 0; j < ordered.Count; j++)
        {
            var morph = ordered[j];
            if (indexByMorph.TryGetValue((morph.Form, morph.Msa, morph.InflType, morph.GuessedString), out mapped[j]))
                continue;
            if (!indexByMsa.TryGetValue((morph.Msa, morph.InflType, morph.GuessedString), out mapped[j]))
                return null;
            if (!Guid.TryParse(morph.Form, out var formGuid) || formGuid == Guid.Empty)
                return null;
            differentForm[j] = CanonicalId.FromGuid(formGuid).Value;
        }
        var acceptance = analysis.MorphemeAcceptance is { } existingAcceptance && existingAcceptance.Count == analysis.Morphs.Count
            ? mapped.Select(index => existingAcceptance[index]).ToArray()
            : analysis.MorphemeAcceptance;
        var signature = analysis.Signature is { } existingSignature && existingSignature.Morphemes.Length == analysis.Morphs.Count
            ? new ReadingSignature([.. mapped.Select((index, pos) => differentForm[pos] is { } allomorphId
                ? existingSignature.Morphemes[index] with { AllomorphId = allomorphId }
                : existingSignature.Morphemes[index])])
            : analysis.Signature;
        return analysis with
        {
            Morphs = ordered,
            MorphemeAcceptance = acceptance,
            Signature = signature,
        };
    }

    /// <summary>
    /// The snapshot's matching Assessment as an <c>assess</c> run returns it, or <see langword="null"/> when the
    /// snapshot has no Baseline or no matching Assessment.
    /// </summary>
    internal static AssessCommandResponse? FromStored(CurrentEvidenceSnapshot snapshot)
    {
        if (snapshot.Baseline is not { } baseline || snapshot.MatchingAssessment is not { } assessment) return null;
        var words = snapshot.EffectiveWords.Select(word =>
        {
            var row = FromRecorded(word);
            if (row.MissedApproved is { } missed)
                row = row with { MissedApproved = missed.Select(reading => snapshot.Navigation is { } navigation
                    ? navigation.Verify(reading) : reading with
                    {
                        Morphs = reading.Morphs.Select(morph => morph with { FieldWorksLink = null }).ToArray(),
                    }).ToArray() };
            row = snapshot.StoredAnalysesByWord.TryGetValue(word.Word, out var stored)
                ? row with { StoredAnalyses = stored, ExpectedAnalysis = ExpectedAnalysis(stored) } : row;
            row = snapshot.WordAnalysesLinksByWord.TryGetValue(word.Word, out var link)
                ? row with { TryWordLink = link } : row;
            row = snapshot.WordformsPresent is { } present
                ? row with { HasNoWordform = !present.Contains(word.Word) } : row;
            row = row with { WordWritingSystem = snapshot.ProjectSummary?.WordWritingSystems.GetValueOrDefault(word.Word) };
            row = row with { ScriptSpelling = snapshot.ScriptSpellingsByWord.GetValueOrDefault(word.Word) };
            row = row with { StoredAnalysesAvailable = snapshot.WordContextAvailable };
            row = snapshot.ResolvedReadingsByWord.TryGetValue(word.Word, out var readings)
                ? row with { Readings = readings } : row;
            return row with { Comparison = CompareSemantics.Compare(row) };
        }).ToArray();
        var summary = CompletionSummary(words);
        var invocationId = assessment.Invocation?.InvocationId ?? string.Empty;
        var measurements = new List<ProducedAssessmentReference>
        {
            new(assessment.AssessmentId, AssessmentKinds.Coverage, invocationId),
        };
        if (snapshot.MatchingCorrectnessAssessmentId is { } correctnessId)
            measurements.Add(new(correctnessId, AssessmentKinds.Correctness, invocationId));
        return new AssessCommandResponse(
            new BaselineCaptureResponse(baseline.Token, baseline.FwDataPath, baseline.SourceLastWriteUtc,
                FieldWorksHeldProject: false, ReusedExistingBytes: true),
            new SelectionProjection(assessment.Selection.Words, []),
            measurements.Select(measurement => measurement.AssessmentId).ToArray(), summary)
        {
            InvocationId = invocationId,
            Words = words,
            CompletionSummary = summary,
            Measurements = measurements,
            TimingOverrideAssessmentIds = snapshot.RerunAssessments.Select(item => item.AssessmentId).ToArray(),
        };
    }

    /// <summary>The first approved analysis, else the sole analysis without an approved opinion.</summary>
    internal static ParserReading? ExpectedAnalysis(IReadOnlyList<ParserReading> analyses) =>
        analyses.FirstOrDefault(analysis => analysis.StoredAnalysisOpinion == ReadingGrade.Approved)
        ?? (analyses.Count == 1 ? analyses[0] : null);
}
