using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Marks the doubled words of a Trial that fit an approved ambiguity pattern (#1456). A word is covered only when the readings it has
/// after the change reduce, by <see cref="GuidePatternMatcher"/>, to exactly one pattern's forms and no analysis of it is disapproved by a person or objected to by the assistant.
/// The owner's rule is unchanged: a doubled word is a defect unless a pattern a person or an Applied agent proposal approved names it, and
/// every acceptance carries the pattern it cites.
/// </summary>
internal static class AmbiguityPatternCover
{
    /// <summary>The limitation a Trial names when the Baseline's patterns could not be read: every double then stays flagged.</summary>
    internal const string PatternsUnavailable = "patterns-unavailable";

    /// <summary>The marked forms and, when the patterns could not be read, the limitation that says so.</summary>
    internal sealed record Marked(IReadOnlyList<ReadingDeltaForm> Forms, string? Limitation);

    /// <summary>When set, supplies the matcher <see cref="TryOpenPatterns"/> returns without opening the Baseline copy.</summary>
    internal static readonly AsyncLocal<GuidePatternMatcher?> PatternsForTests = new();

    /// <summary>Opens the current Baseline's approved ambiguity patterns once, reporting whether loading failed.</summary>
    internal static (GuidePatternMatcher? Patterns, bool Failed) TryOpenPatterns(MotifDatabase database, string projectKey)
    {
        if (PatternsForTests.Value is { } injected) return (injected.Counting == 0 ? null : injected, false);
        try
        {
            // No Baseline record means no patterns to read; a record whose copy is gone is a failed read.
            if ((TrialProjectRead.Current?.Baseline(database) ??
                new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(projectKey)) is not { } baseline) return (null, false);
            if (!File.Exists(baseline.FwDataPath) && !Directory.Exists(baseline.FwDataPath)) return (null, true);
            using var reader = TrialProjectRead.OpenBaseline(baseline.FwDataPath);
            var patterns = GuidePatternMatcher.Build(reader.Cache, SIL.Motif.Commands.Queries.Subjects.GuideSubject.IndexOf(reader.Cache));
            return (patterns.Counting == 0 ? null : patterns, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // LCM can fail in many ways; no pattern then covers a word, so every double stays flagged, visibly.
            return (null, true);
        }
    }

    /// <summary>Marks doubled words using a matcher already opened by <see cref="TryOpenPatterns"/>.</summary>
    internal static Marked Mark(MotifDatabase database, string projectKey, IReadOnlyList<ReadingDeltaForm> forms,
        GuidePatternMatcher? preloaded, bool preloadFailed)
    {
        var candidates = forms.Where(IsCandidate).ToArray();
        if (candidates.Length == 0) return new Marked(forms, null);
        if (preloadFailed) return new Marked(forms, PatternsUnavailable);
        if (preloaded is null) return new Marked(forms, null);
        try
        {
            var disapproved = DisapprovedWords(database, candidates.Select(form => form.Word).ToArray());
            return new Marked(Mark(forms, preloaded, disapproved), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new Marked(forms, PatternsUnavailable);
        }
    }

    /// <summary>
    /// The forms with the pattern each doubled one fits. The patterns come only from the current Baseline's published copy, never from the Trial copy,
    /// so a Proposal cannot excuse its own doubles (the gate is also held by the Trial being current). A Baseline that cannot be read leaves every
    /// double flagged and the result says so with <see cref="PatternsUnavailable"/>, so a read that worked before never fails and nothing is excused silently.
    /// </summary>
    internal static Marked Mark(MotifDatabase database, string projectKey, IReadOnlyList<ReadingDeltaForm> forms)
    {
        var candidates = forms.Where(IsCandidate).ToArray();
        if (candidates.Length == 0) return new Marked(forms, null);
        var (patterns, failed) = TryOpenPatterns(database, projectKey);
        return Mark(database, projectKey, forms, patterns, failed);
    }

    /// <summary>
    /// The words a person has disapproved an analysis of, or the assistant has objected to one that no person approved, read once for the gate and for the
    /// doubled-word statistics (#1462) so they cannot disagree. A person's Approved on the same reading overrides the Objection.
    /// </summary>
    internal static IReadOnlySet<string> DisapprovedWords(MotifDatabase database, IReadOnlyCollection<string> words)
    {
        var nfd = words.SelectMany(Spellings).Distinct(StringComparer.Ordinal).ToArray();
        var opinions = TrialAlertReader.OpinionsOf(database, database.Project, nfd);
        return words.Where(word => Disputed(Spellings(word).Select(opinions))).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Whether the opinions on a word's spellings stop a pattern excusing it: any person's Disapproved, or an Objection on a reading no person approved.</summary>
    internal static bool Disputed(IEnumerable<SIL.Motif.Host.HandAnalysis.WordOpinions> spellings)
    {
        var all = spellings.ToArray();
        if (all.Any(opinions => !opinions.HumanDisapproved.IsDefaultOrEmpty)) return true;
        var approved = all.SelectMany(opinions => opinions.HumanApproved.IsDefaultOrEmpty ? [] : opinions.HumanApproved).Select(item => item.SenseFree()).ToHashSet();
        return all.SelectMany(opinions => opinions.AssistantDisapproved.IsDefaultOrEmpty ? [] : opinions.AssistantDisapproved)
            .Any(objected => !approved.Contains(objected.SenseFree()));
    }

    // A case-expanded word is also held to a disapproval stored on its lower-case spelling.
    private static IEnumerable<string> Spellings(string word)
    {
        yield return word.Normalize(System.Text.NormalizationForm.FormD);
        yield return word.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
    }

    /// <summary>The same marking over a matcher already built: the pure rule the gate tests hold. The cover rule is <see cref="GuidePatternMatcher"/>, shared with the read side (#1467).</summary>
    /// <param name="forms">The Trial's deltas.</param>
    /// <param name="patterns">The matcher of the Guide's patterns.</param>
    /// <param name="disapproved">The words a person has disapproved, or the assistant has objected to, an analysis of.</param>
    internal static IReadOnlyList<ReadingDeltaForm> Mark(IReadOnlyList<ReadingDeltaForm> forms, GuidePatternMatcher patterns, IReadOnlySet<string> disapproved) =>
        [.. forms.Select(form =>
        {
            // The pattern that covered the Baseline's readings: a report says which words are new to a pattern.
            var before = form.BeforeReadings.Count < 2 || form.BeforeCount != form.BeforeReadings.Count ? null : Cover(patterns, form.BeforeReadings);
            var marked = before is null ? form : form with { PatternBefore = CanonicalId.FromGuid(before.Id).Value };
            // A repeated copy of a reading is a double no pattern names: cover only a word whose readings each occur once.
            if (!IsCandidate(form) || form.AfterReadings.Count < 2 || form.AfterCount != form.AfterReadings.Count) return marked;
            return Cover(patterns, form.AfterReadings) is not { } found ? marked
                : marked with { Pattern = new ReadingPatternCover(CanonicalId.FromGuid(found.Id).Value, found.Name,
                    CanonicalId.FromGuid(found.Section).Value, disapproved.Contains(form.Word)) };
        })];

    private static GdrPattern? Cover(GuidePatternMatcher patterns, IReadOnlyList<ReadingSignature> readings) =>
        Covering(patterns, readings).FirstOrDefault();

    /// <summary>Every pattern whose forms the readings reduce to, in id order: the one cover rule the gate and the statistics share.</summary>
    internal static IReadOnlyList<GdrPattern> Covering(GuidePatternMatcher patterns, IReadOnlyList<ReadingSignature> readings) =>
        [.. patterns.Cover([.. readings.Select(WordReadingOf)]).OrderBy(pattern => pattern.Id)];

    // A Trial Reading as the read side's reading: identity only, so no morph has a recorded place.
    internal static WordReading WordReadingOf(ReadingSignature reading) =>
        new([.. reading.Morphemes.Select(morpheme => new ReadingMorph(morpheme.AllomorphId ?? "", morpheme.MsaId ?? "", "", MorphPlace.NotRecorded,
            Entry: morpheme.EntryId, Kind: (morpheme.IsStem ? MorphKinds.Stem : MorphKinds.Inflectional)))]);

    private static bool IsCandidate(ReadingDeltaForm form) =>
        form.Classes.Contains(ReadingDeltaClasses.Doubled) || form.Classes.Contains(ReadingDeltaClasses.NewCompetingParse);
}
