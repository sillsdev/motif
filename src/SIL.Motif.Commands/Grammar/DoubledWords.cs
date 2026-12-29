using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Grammar;

/// <summary>
/// The ambiguity patterns of the current Baseline's Guide as the doubled-word statistics read them (#1462): the counting patterns, the matcher that
/// says which cover a word, or why none could be read. A pattern says "these doublings are fine"; it never reaches the grammar or the parser.
/// </summary>
/// <param name="Patterns">The patterns that count: applied, ok, not retired.</param>
/// <param name="Matcher">The one matcher the read side uses; null when the patterns could not be read.</param>
/// <param name="Unavailable">Why no pattern could be read; null when they were.</param>
/// <param name="DisapprovedOf">The words a person has disapproved an analysis of, read as the gate reads them (<see cref="AmbiguityPatternCover.DisapprovedWords"/>); null reads none.</param>
internal sealed record PatternRead(IReadOnlyList<GdrPattern> Patterns, GuidePatternMatcher? Matcher, string? Unavailable,
    Func<IReadOnlyCollection<string>, IReadOnlySet<string>>? DisapprovedOf = null)
{
    internal static PatternRead None(string reason) => new([], null, reason);

    /// <summary>Reads the Guide of the project's current Baseline; a Baseline or Guide that cannot be read leaves every doubled word unexcused, and says why.</summary>
    internal static PatternRead Read(MotifDatabase database, ProjectLocator project)
    {
        try
        {
            if (new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project)) is not { } baseline)
                return None("The project has no Baseline, so no ambiguity pattern was read.");
            if (!File.Exists(baseline.FwDataPath) && !Directory.Exists(baseline.FwDataPath))
                return None("The current Baseline's copy is gone, so no ambiguity pattern was read. Capture a new Baseline.");
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var matcher = GuidePatternMatcher.Build(reader.Cache, SIL.Motif.Commands.Queries.Subjects.GuideSubject.IndexOf(reader.Cache));
            var counting = SIL.Motif.Commands.Queries.Subjects.GuideSubject.IndexOf(reader.Cache).Sections.SelectMany(section => section.Patterns)
                .Where(GuidePatternRules.Counts).ToArray();
            return new PatternRead(counting, matcher, null, words => AmbiguityPatternCover.DisapprovedWords(database, words));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return None("The Baseline's Guide could not be read (" + exception.Message + "), so no ambiguity pattern was read.");
        }
    }
}

/// <summary>The counts and the per-pattern rows of one stored parse.</summary>
internal sealed record DoubledWordStatistics(DoubledWordCounts Counts, IReadOnlyList<DuplicationPattern> Patterns);

/// <summary>
/// Counts a stored parse's doubled words against the Guide's applied ambiguity patterns. A doubled word is accounted for when every reading is approved or
/// an applied pattern covers its variation; a person's Disapproved reading stops a pattern excusing the word, and nothing else does (no dispute or
/// oracle check: a pattern is an "I don't care" signal). The cover is the one <see cref="GuidePatternMatcher"/> the read side uses.
/// </summary>
internal static class DoubledWords
{
    internal static DoubledWordStatistics Measure(StoredParse parse)
    {
        var read = parse.Patterns;
        var matcher = read?.Matcher;
        var patterns = read?.Patterns ?? [];
        var note = read?.Unavailable ?? (read is null ? "No Guide was read, so no ambiguity pattern could excuse or match a word." : null);
        // Only a person's Disapproved reading stops a pattern excusing a word.
        var disapprovedWords = DisapprovedDoubled(parse, read, ref note);
        var covers = new int[patterns.Count];
        var excuses = new int[patterns.Count];
        var onlyOne = new int[patterns.Count];
        var oneSided = new int[patterns.Count];
        var index = patterns.Select((pattern, at) => (pattern.Id, at)).ToDictionary(pair => pair.Id, pair => pair.at);
        int total = 0, accounted = 0, patternOnly = 0;
        var unreadable = 0;
        foreach (var word in parse.Words)
        {
            if (!parse.Measured.TryGetValue(word, out var row) || !row.Outcome.TryParseStoredOutcome(out var outcome) || outcome != WordOutcome.Analysed) continue;
            var count = Math.Max(row.Analyses.Count, row.Morphology?.Analyses.Count ?? 0);
            var signatures = SignaturesOf(row);
            var readings = signatures?.Select(SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.WordReadingOf).ToArray();
            if (readings is null && count > 0 && patterns.Count > 0) unreadable++;
            var grades = row.ReadingGrades ?? [];
            var covering = count >= 2 && signatures is not null && matcher is not null ? SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.Covering(matcher, signatures) : [];
            var disapproved = disapprovedWords.Contains(word);
            var allApproved = grades.Count == count && count > 0 && grades.All(grade => grade == ReadingGrade.Approved);
            if (count >= 2)
            {
                total++;
                if (allApproved || covering.Count > 0 && !disapproved) accounted++;
                foreach (var pattern in covering)
                {
                    var at = index[pattern.Id];
                    covers[at]++;
                    if (!allApproved && !disapproved) excuses[at]++;
                }
            }
            if (readings is null || patterns.Count == 0) continue;
            var coveredIds = covering.Select(pattern => pattern.Id).ToHashSet();
            var matched = new HashSet<int>();
            foreach (var reading in readings)
                foreach (var found in matcher!.Matching(reading))
                    matched.Add(index[found.Id]);
            foreach (var at in matched)
            {
                if (coveredIds.Contains(patterns[at].Id)) continue;
                oneSided[at]++;
                if (count == 1) onlyOne[at]++;
            }
            if (count == 1 && matched.Count > 0) patternOnly++;
        }
        if (note is null && unreadable > 0)
            note = $"{unreadable:N0} parsed word types carry no frozen Reading identity in the stored parse, so no pattern could cover or match them. Assess again to store it.";
        var rows = patterns.Select((pattern, at) => new DuplicationPattern(CanonicalId.FromGuid(pattern.Id).Value, pattern.Name,
                pattern.Block?.Class ?? "", CanonicalId.FromGuid(pattern.Section).Value, covers[at], excuses[at], onlyOne[at], oneSided[at],
                covers[at] + oneSided[at] == 0 ? null : (double)oneSided[at] / (covers[at] + oneSided[at])))
            .OrderByDescending(row => row.Covers).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
        return new DoubledWordStatistics(new DoubledWordCounts(total, accounted, total - accounted, patternOnly, patterns.Count, note), rows);
    }

    // The doubled words a person disapproved an analysis of; none, with a note, when unreadable.
    private static IReadOnlySet<string> DisapprovedDoubled(StoredParse parse, PatternRead? read, ref string? note)
    {
        if (read?.DisapprovedOf is not { } disapprovedOf || read.Patterns.Count == 0) return new HashSet<string>();
        var doubled = parse.Words.Where(word => parse.Measured.TryGetValue(word, out var row)
            && Math.Max(row.Analyses.Count, row.Morphology?.Analyses.Count ?? 0) >= 2).ToArray();
        try { return disapprovedOf(doubled); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            note ??= "The project's approvals could not be read (" + exception.Message + "), so no Disapproved reading stopped a pattern excusing a word.";
            return new HashSet<string>();
        }
    }

    // The word's readings as the cover rule reads them; null when any reading carries no frozen identity.
    private static IReadOnlyList<ReadingSignature>? SignaturesOf(AssessedWord word)
    {
        if (word.Morphology is not { Analyses.Count: > 0 } morphology) return null;
        var signatures = new List<ReadingSignature>();
        foreach (var analysis in morphology.Analyses)
        {
            if (analysis.Signature is not { } signature) return null;
            signatures.Add(signature);
        }
        return signatures;
    }
}
