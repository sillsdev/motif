using System.IO;
using SIL.Motif.Contract.Diagnostics;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Baselines;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Finds the Selection's words each grammar finding touches, from what its subjects reach and the stored Parse all
/// words: exact identity uses, membership candidates, and spelling candidates, kept separate in that order.
/// </summary>
public static class WarningWordsQuery
{
    /// <summary>
    /// <paramref name="check"/> with each finding's words from stored Parse all words matching the checked
    /// Baseline and default Selection; words remain unknown when matching context is unavailable.
    /// </summary>
    internal static GrammarCheckResponse WithYourWords(MotifDatabase database, ProjectLocator project,
        GrammarCheckResponse check, BaselineToken checkedBaseline,
        IReadOnlyList<EntryAnalysisCandidate>? entryAnalyses = null,
        (IReadOnlyList<LexiconFormFact> Entries, IReadOnlyList<SenseGlossFact> Senses)? surfaceEchoFacts = null)
    {
        SIL.Motif.Contract.Commands.CommandOutcome<CurrentEvidenceSnapshot> current;
        try
        {
            current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project, includeResolvedReadings: true);
        }
        catch (BaselineSummaryMissingException)
        {
            return check with
            {
                Findings = check.Findings.Select(finding => finding with { YourWords = null }).ToArray(),
            };
        }
        var navigation = current.Succeeded && current.Value!.Baseline?.Token == checkedBaseline
            ? current.Value.Navigation : null;
        check = (navigation ?? SavedProjectNavigation.Read(project.FullFwDataPath, checkedBaseline.ProjectIdentity)).Verify(check);
        if (!current.Succeeded || current.Value!.Baseline?.Token != checkedBaseline ||
            current.Value.Assessment is not { } assessment)
            return check with { Findings = check.Findings.Select(finding => finding with { YourWords = null }).ToArray() };
        var surfaceEchoes = surfaceEchoFacts is { } facts
            ? ComputeSurfaceEchoes(facts, assessment.Words.Select(w => (w.Word, w.Morphology)), current.Value.Selection?.RankCounts)
            : check.SurfaceEchoes;
        check = StoredParseWarnings.Merge(check, current.Value) with
        {
            MultiReadingTypes = MultiReadingTypesReader.Read(assessment.Words),
            UnreachedMeanings = entryAnalyses is null
                ? null
                : UnreachedMeaningsReader.Read(entryAnalyses, assessment.Words, current.Value.Selection?.RankCounts),
            SurfaceEchoes = surfaceEchoes,
        };
        return WithYourWords(check, assessment.Words, includeResolvedReadings: true);
    }

    internal static SurfaceEchoSummary ComputeSurfaceEchoes(
        (IReadOnlyList<LexiconFormFact> Entries, IReadOnlyList<SenseGlossFact> Senses) facts,
        IEnumerable<(string Word, ParseWordEvidence? Morphology)> words,
        IReadOnlyDictionary<string, int>? rankCounts)
    {
        var parsedByEntry = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var uses = new List<SurfaceEchoReadingUse>();
        var hasCounts = rankCounts is { Count: > 0 };
        var totalRunning = hasCounts ? 0L : (long?)null;

        foreach (var (word, morphology) in words)
        {
            long? count = null;
            if (hasCounts)
            {
                if (rankCounts!.TryGetValue(word, out var found))
                    count = found;
                else if (rankCounts.TryGetValue(word.Normalize(System.Text.NormalizationForm.FormC), out var foundC))
                    count = foundC;
                else if (rankCounts.TryGetValue(word.Normalize(System.Text.NormalizationForm.FormD), out var foundD))
                    count = foundD;
                if (count is { } value)
                    totalRunning += value;
                else
                    totalRunning = null;
            }

            List<string>? entryIds = null;
            if (morphology is { InvalidShape: false, Refusal: null, Analyses.Count: > 0 } morph)
            {
                foreach (var analysis in morph.Analyses)
                {
                    if (analysis.Signature is not { } sig) continue;
                    foreach (var morpheme in sig.Morphemes)
                    {
                        if (string.IsNullOrEmpty(morpheme.EntryId)) continue;
                        entryIds ??= [];
                        if (!entryIds.Contains(morpheme.EntryId, StringComparer.Ordinal))
                            entryIds.Add(morpheme.EntryId);
                        if (morpheme.IsStem)
                        {
                            if (!parsedByEntry.TryGetValue(morpheme.EntryId, out var set))
                                parsedByEntry[morpheme.EntryId] = set = new HashSet<string>(StringComparer.Ordinal);
                            set.Add(word);
                        }
                    }
                }
            }

            if (entryIds is { Count: > 0 })
                uses.Add(new SurfaceEchoReadingUse(word, entryIds, count));
        }

        var enrichedEntries = parsedByEntry.Count == 0
            ? facts.Entries
            : facts.Entries.Select(entry => parsedByEntry.TryGetValue(entry.EntryId, out var parsed)
                ? entry with { ParsedWordForms = [.. parsed] }
                : entry).ToArray();
        var index = SurfaceEchoDetector.BuildIndex(enrichedEntries, facts.Senses);
        return SurfaceEchoDetector.Summarize(index, uses, totalRunning, readingsAvailable: true);
    }

    /// <summary><paramref name="check"/> with each finding's words in <paramref name="words"/>.</summary>
    public static GrammarCheckResponse WithYourWords(GrammarCheckResponse check,
        IReadOnlyList<AssessmentWordResult> words)
        => WithYourWords(check, words, includeResolvedReadings: false);

    private static GrammarCheckResponse WithYourWords(GrammarCheckResponse check,
        IReadOnlyList<AssessmentWordResult> words, bool includeResolvedReadings)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check with
        {
            Findings = check.Findings.Select(finding =>
                finding with { YourWords = YourWordsOf(finding, words, includeResolvedReadings) }).ToArray(),
        };
    }

    /// <summary>
    /// The words <paramref name="finding"/> touches, or <see langword="null"/> when a subject was stored without
    /// what it reaches. Exact uses take precedence over membership candidates, then spelling candidates.
    /// </summary>
    public static WarningWords? YourWordsOf(GrammarWarning finding, IReadOnlyList<AssessmentWordResult> words)
        => YourWordsOf(finding, words, includeResolvedReadings: false);

    private static WarningWords? YourWordsOf(GrammarWarning finding, IReadOnlyList<AssessmentWordResult> words,
        bool includeResolvedReadings)
    {
        ArgumentNullException.ThrowIfNull(finding);
        ArgumentNullException.ThrowIfNull(words);
        if (finding.Subject.Any(part => part.ObjectId is not null && part.Reach is null)) return null;
        var named = finding.Subject.Where(part => part.Reach is not null).ToArray();
        var reaches = named.Select(part => part.Reach!).ToArray();

        var routes = reaches.Where(reach => reach.IsRoute).ToArray();
        if (routes.Length > 0)
        {
            var exactRoutes = routes.Where(reach => reach.Path is not
                (WarningWordsPath.Spelling or WarningWordsPath.Membership)).ToArray();
            var membershipRoutes = routes.Where(reach => reach.Path == WarningWordsPath.Membership)
                .Concat(routes.Where(reach => reach.MembershipAllomorphIds.Count > 0 ||
                    reach.MembershipGrammaticalInfoIds.Count > 0)
                    .Select(reach => new WarningReach(WarningWordsPath.Membership)
                    {
                        AllomorphIds = reach.MembershipAllomorphIds,
                        GrammaticalInfoIds = reach.MembershipGrammaticalInfoIds,
                    })).ToArray();
            var exact = ByIdentity(words, exactRoutes).ToArray();
            var stronger = exact.Select(word => word.Row.Word).ToHashSet(StringComparer.Ordinal);
            var members = ByIdentity(words, membershipRoutes)
                .Where(word => stronger.Add(word.Row.Word)).ToArray();
            var spelled = words.Where(word => !stronger.Contains(word.Word) && routes.Any(reach =>
                    (!IsLexicalSpelling(reach) || !HasAnalysis(word)) &&
                    reach.Spellings.Select(Fold).Any(spelling => spelling.Length > 0 && Fold(word.Word).Contains(spelling))))
                .Select(word => new ObjectUseWord(WordRowProjection.Of(word))).ToArray();
            var paths = routes.Select(reach => reach.Path);
            if (exactRoutes.Length > 0)
                return Found(WarningWordsMatch.Identity, words, exact, paths, includeResolvedReadings) with
                {
                    MembershipCandidates = Found(WarningWordsMatch.Membership, words, members, [], includeResolvedReadings).Words,
                    SpellingCandidates = spelled,
                };
            if (membershipRoutes.Length > 0)
                return Found(WarningWordsMatch.Membership, words, members, paths, includeResolvedReadings) with { SpellingCandidates = spelled };
            return Found(WarningWordsMatch.Spelling, words, spelled, paths, includeResolvedReadings);
        }

        var unattributed = WarningReach.Unattributed(reaches);
        var path = unattributed?.Path ?? WarningWordsPath.UnresolvedIdentity;
        return new WarningWords(path switch
        {
            WarningWordsPath.MissingObject => WarningWordsMatch.MissingObject,
            WarningWordsPath.ProjectWide => WarningWordsMatch.ProjectWide,
            _ => WarningWordsMatch.UnresolvedIdentity,
        }, [], [])
        {
            Reason = unattributed?.Reason ?? WarningAttributionReason.NoSubject,
            Paths = [path],
        };
    }

    /// <summary>
    /// The confirmed words <paramref name="findings"/> touch, each counted once, with attribution completeness.
    /// Spelling and membership candidates stay separate from confirmed identity matches.
    /// Returns <see langword="null"/> when no finding has available word evidence; no findings gives complete zero.
    /// </summary>
    public static WarningWordsTouched? Touched(IReadOnlyList<GrammarWarning> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count > 0 && findings.All(finding => finding.YourWords is null)) return null;
        var limits = findings.SelectMany(finding => finding.AttributionLimits.Concat(
            finding.AttributionReason is { } reason ? [reason] : [])).Distinct().ToArray();
        var unavailable = findings.Count(finding => finding.YourWords is null);
        var rows = new Dictionary<string, (ObjectUseWord Word, int Strength)>(StringComparer.Ordinal);
        foreach (var yours in findings.Select(finding => finding.YourWords).OfType<WarningWords>())
        {
            Add(yours.Words, yours.Match switch
            {
                WarningWordsMatch.Identity => 3,
                WarningWordsMatch.Membership => 2,
                _ => 1,
            });
            Add(yours.MembershipCandidates, 2);
            Add(yours.SpellingCandidates, 1);
        }
        var touched = rows.Values.Where(row => row.Strength == 3).Select(row => row.Word).ToArray();
        return new WarningWordsTouched(touched.Length,
            touched.Count(word => word.Row.Outcome == WordRowOutcome.NoParse),
            ObjectUsesQuery.Split(touched).ByMeaning)
        {
            ByMembershipOnly = rows.Values.Count(row => row.Strength == 2),
            BySpellingOnly = rows.Values.Count(row => row.Strength == 1),
            IsComplete = unavailable == 0 && limits.Length == 0,
            AttributionLimits = limits,
            UnavailableFindingCount = unavailable,
        };

        void Add(IReadOnlyList<ObjectUseWord> words, int strength)
        {
            foreach (var word in words)
                if (!rows.TryGetValue(word.Row.Word, out var seen) || seen.Strength < strength)
                    rows[word.Row.Word] = (word, strength);
        }
    }

    /// <summary>
    /// Counts the words findings that name a project item touch, leaving unnamed findings out of the aggregate.
    /// </summary>
    /// <param name="findings">The findings whose named-item word evidence is counted.</param>
    /// <returns>
    /// The distinct word evidence, or <see langword="null"/> when there are no named findings or their word evidence
    /// is unavailable.
    /// </returns>
    public static WarningWordsTouched? TouchedNamed(IReadOnlyList<GrammarWarning> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var named = findings.Where(finding => finding.NamesItem).ToArray();
        return named.Length == 0 ? null : Touched(named);
    }

    private static IEnumerable<ObjectUseWord> ByIdentity(IReadOnlyList<AssessmentWordResult> words,
        IReadOnlyList<WarningReach> reaches)
    {
        var found = new Dictionary<string, ObjectUseWord>(StringComparer.Ordinal);
        foreach (var reach in reaches)
        {
            Add(ObjectUsesQuery.Split(words.Where(word => word.Morphology?.Analyses.SelectMany(analysis => analysis.Morphs)
                    .Any(morph => reach.AllomorphIds.Any(id => SameId(id, morph.Form)) ||
                        reach.GrammaticalInfoIds.Any(id => SameId(id, morph.Msa))) == true)
                .Select(word => new ObjectUseWord(WordRowProjection.Of(word))).ToArray()));
            foreach (var id in reach.AllomorphIds)
                Add(ObjectUsesQuery.UsesOf(words, new ObjectUseRef { AllomorphId = id }));
            foreach (var id in reach.GrammaticalInfoIds)
                Add(ObjectUsesQuery.UsesOf(words, new ObjectUseRef { GrammaticalInfoId = id }));
        }
        return found.Values;

        void Add(ObjectUseWords uses)
        {
            foreach (var word in uses.Words) found.TryAdd(word.Row.Word, word);
        }
    }

    private static bool IsLexicalSpelling(WarningReach reach) =>
        (reach.Path is WarningWordsPath.Uses or WarningWordsPath.ThroughAllomorphs) && reach.AllomorphIds.Count > 0;

    private static bool HasAnalysis(AssessmentWordResult word) => word.StoredAnalyses.Count > 0 ||
        word.Readings is { Count: > 0 } || word.Morphology is { Analyses.Count: > 0 };

    private static bool SameId(string left, string? right) =>
        ObjectIdentity.Same(ObjectIdentity.Create("model", left), ObjectIdentity.Create("model", right));

    private static WarningWords Found(WarningWordsMatch match, IReadOnlyList<AssessmentWordResult> words,
        IEnumerable<ObjectUseWord> found, IEnumerable<WarningWordsPath> paths, bool includeResolvedReadings)
    {
        var order = words.Select((word, index) => (word.Word, index))
            .ToDictionary(pair => pair.Word, pair => pair.index, StringComparer.Ordinal);
        var rows = found.Select(word => word with
        {
            Row = word.Row with
            {
                PanGlossReadingAvailability = includeResolvedReadings
                    ? WordRowReadingAvailability.Included
                    : WordRowReadingAvailability.NotRequested,
            },
        });
        var split = ObjectUsesQuery.Split(rows.OrderBy(word => order[word.Row.Word]).ToArray());
        return new WarningWords(match, split.Words, split.ByMeaning) { Paths = paths.Distinct().ToArray() };
    }

    // Spelling compares canonically decomposed and case-folded, so a sentence-initial capital still matches.
    private static string Fold(string text) =>
        text.Normalize(System.Text.NormalizationForm.FormD).ToLowerInvariant();
}
