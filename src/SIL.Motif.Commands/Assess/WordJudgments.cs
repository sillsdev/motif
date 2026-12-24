using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Texts;

namespace SIL.Motif.Commands.Assess;

/// <summary>The stored opinions on selected words in one loaded Baseline.</summary>
internal sealed record ProjectWordContext(
    IReadOnlyDictionary<string, string> Standings,
    IReadOnlyDictionary<string, int> OccurrencesByWord,
    bool HasTextSelection,
    IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> Approved,
    IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> Rejected,
    IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> Candidates);

/// <summary>What the project's people have decided about a parsed word, as a stored row records it.</summary>
internal sealed class WordJudgments
{
    private readonly LcmCache _cache;
    private readonly string _projectName;
    private readonly Dictionary<string, ParserReading[]?> _namedMissed = new(StringComparer.Ordinal);

    private WordJudgments(LcmCache cache, string projectName, ProjectWordContext context,
        SavedProjectNavigation navigation, BaselineWordContext? stored) =>
        (_cache, _projectName, Context, Navigation, Stored) = (cache, projectName, context, navigation, stored);

    internal ProjectWordContext Context { get; }

    internal SavedProjectNavigation Navigation { get; }

    /// <summary>The words' stored analyses with their links; null when only counts are wanted.</summary>
    internal BaselineWordContext? Stored { get; }

    internal static WordJudgments Read(LcmCache cache, ProjectLocator project, BaselineToken baseline,
        IReadOnlyList<string> words, IReadOnlyList<Guid> textIds, bool withStored)
    {
        var context = ReadContext(cache, words, textIds);
        var navigation = SavedProjectNavigation.Read(project.FullFwDataPath, baseline.ProjectIdentity);
        var stored = withStored
            ? BaselineWordContext.Read(cache, navigation, words, context.Approved, context.Rejected, context.Candidates)
            : null;
        return new(cache, Path.GetFileNameWithoutExtension(project.FullFwDataPath), context, navigation, stored);
    }

    /// <summary>The row with its standing, grades, comparison and missed approved readings as of this Baseline.</summary>
    internal AssessedWord Judge(AssessedWord word)
    {
        var missed = NameMissed(word.Word, word.Correctness);
        return word with
        {
            ProjectStanding = Context.Standings.GetValueOrDefault(word.Word),
            ReadingGrades = Grades(word.Word, word.Morphology),
            AnalysisComparison = CompareSemantics.Capture(new CompareWordFacts(
                Context.Standings.GetValueOrDefault(word.Word), word.Outcome, word.IsIncomplete,
                word.Morphology, null, word.Correctness?.Unmatched.Count ?? 0)
            {
                StoredAnalyses = StoredAnalyses(word.Word),
                StoredAnalysesAvailable = true,
                MissedApproved = missed,
            }),
            MissedApprovedCount = word.Correctness?.Unmatched.Count,
            MissedApproved = missed,
        };
    }

    // Named once and recorded, so a later read of the stored words glosses them as this run does.
    private ParserReading[]? NameMissed(string word, WordCorrectness? correctness)
    {
        if (correctness is null || correctness.Unmatched.Count == 0) return [];
        if (_namedMissed.TryGetValue(word, out var named)) return named;
        return _namedMissed[word] = correctness.Unmatched
            .Select(index => correctness.Expectations[index])
            .Select(missed => AssessCommand.ReadStoredAnalysis(_cache, _projectName, missed, ReadingGrade.Approved, Navigation.LinkFor))
            .ToArray();
    }

    // One grade per produced analysis, in Readings' own order, using the same match Correctness uses.
    private IReadOnlyList<string>? Grades(string word, ParseWordEvidence? morphology)
    {
        if (morphology is null) return null;
        var approved = Context.Approved.GetValueOrDefault(word) ?? [];
        var disapproved = Context.Rejected.GetValueOrDefault(word) ?? [];
        var candidates = Context.Candidates.GetValueOrDefault(word) ?? [];
        return morphology.Analyses.Select(analysis =>
            approved.Any(expected => MorphologyCorrectness.Matches(analysis, expected)) ? ReadingGrade.Approved
            : disapproved.Any(expected => MorphologyCorrectness.Matches(analysis, expected)) ? ReadingGrade.Disapproved
            : candidates.Any(expected => MorphologyCorrectness.Matches(analysis, expected)) ? ReadingGrade.Candidate
            : ReadingGrade.NoOpinion).ToArray();
    }

    private IReadOnlyList<ParserReading> StoredAnalyses(string word)
    {
        if (Stored is not null) return Stored.Analyses.GetValueOrDefault(word) ?? [];
        IEnumerable<ParserReading> Of(IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> opinions, string opinion) =>
            (opinions.GetValueOrDefault(word) ?? []).Select(analysis => new ParserReading([])
            { StoredAnalysisId = analysis.SourceAnalysisId, StoredAnalysisOpinion = opinion, Identity = analysis });
        return Of(Context.Approved, ReadingGrade.Approved).Concat(Of(Context.Rejected, ReadingGrade.Disapproved))
            .Concat(Of(Context.Candidates, ReadingGrade.Candidate)).ToArray();
    }

    private static ProjectWordContext ReadContext(LcmCache cache, IReadOnlyList<string> words, IReadOnlyList<Guid> textIds)
    {
        // Only the selected words: a lexicon-wide read builds every analysis in the project.
        var forms = ApprovedMorphologyReader.FormsOf(words);
        var approved = ApprovedMorphologyReader.Read(cache, forms);
        var rejected = ApprovedMorphologyReader.ReadDisapproved(cache, forms);
        var candidates = ApprovedMorphologyReader.ReadCandidates(cache, forms);
        var misspelled = ApprovedMorphologyReader.ReadIncorrectSpellings(cache, forms);
        var standings = words.Distinct(StringComparer.Ordinal).ToDictionary(word => word, word => ProjectStandings.Of(
            approved.GetValueOrDefault(word)?.Count ?? 0,
            candidates.GetValueOrDefault(word)?.Count ?? 0,
            rejected.GetValueOrDefault(word)?.Count ?? 0,
            misspelled.Contains(word)), StringComparer.Ordinal);
        var occurrences = textIds.Count == 0
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : TextOccurrenceReader.Read(cache, textIds).OccurrencesByWord;
        return new ProjectWordContext(standings, occurrences, textIds.Count > 0, approved, rejected, candidates);
    }
}
