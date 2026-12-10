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
/// after the change reduce, by <see cref="GuidePatternMatcher"/>, to exactly one pattern's forms and no analysis of it is disapproved by a person.
/// The owner's rule is unchanged: a doubled word is a defect unless a pattern a person or an Applied agent proposal approved names it, and
/// every acceptance carries the pattern it cites.
/// </summary>
internal static class AmbiguityPatternCover
{
    /// <summary>The limitation a Trial names when the Baseline's patterns could not be read: every double then stays flagged.</summary>
    internal const string PatternsUnavailable = "patterns-unavailable";

    /// <summary>The marked forms and, when the patterns could not be read, the limitation that says so.</summary>
    internal sealed record Marked(IReadOnlyList<ReadingDeltaForm> Forms, string? Limitation);

    /// <summary>
    /// The forms with the pattern each doubled one fits. The patterns come only from the current Baseline's published copy, never from the Trial copy,
    /// so a Proposal cannot excuse its own doubles (the gate is also held by the Trial being current). A Baseline that cannot be read leaves every
    /// double flagged and the result says so with <see cref="PatternsUnavailable"/>, so a read that worked before never fails and nothing is excused silently.
    /// </summary>
    internal static Marked Mark(MotifDatabase database, string projectKey, IReadOnlyList<ReadingDeltaForm> forms)
    {
        var candidates = forms.Where(IsCandidate).ToArray();
        if (candidates.Length == 0) return new Marked(forms, null);
        try
        {
            // A project with no Baseline copy has no patterns to read; that is not a failure to read them.
            if (new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(projectKey) is not { } baseline ||
                (!File.Exists(baseline.FwDataPath) && !Directory.Exists(baseline.FwDataPath)))
                return new Marked(forms, null);
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var patterns = GuidePatternMatcher.Build(reader.Cache, SIL.Motif.Commands.Queries.Subjects.GuideSubject.IndexOf(reader.Cache));
            if (patterns.Counting == 0) return new Marked(forms, null);
            var words = candidates.Select(form => form.Word).ToArray();
            var disapproved = ApprovedMorphologyReader.ReadDisapproved(reader.Cache, ApprovedMorphologyReader.FormsOf(words));
            var contested = words.Where(word => disapproved.TryGetValue(word.Normalize(System.Text.NormalizationForm.FormD), out var rows) && rows.Count > 0)
                .ToHashSet(StringComparer.Ordinal);
            return new Marked(Mark(forms, patterns, contested), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // LCM can fail in many ways; no pattern then covers a word, so every double stays flagged, visibly.
            return new Marked(forms, PatternsUnavailable);
        }
    }

    /// <summary>The same marking over a matcher already built: the pure rule the gate tests hold. The cover rule is <see cref="GuidePatternMatcher"/>, shared with the read side (#1467).</summary>
    /// <param name="forms">The Trial's deltas.</param>
    /// <param name="patterns">The matcher of the Guide's patterns.</param>
    /// <param name="contested">The words a person has disapproved an analysis of.</param>
    internal static IReadOnlyList<ReadingDeltaForm> Mark(IReadOnlyList<ReadingDeltaForm> forms, GuidePatternMatcher patterns, IReadOnlySet<string> contested) =>
        [.. forms.Select(form =>
        {
            // The pattern that covered the Baseline's readings: a report says which words are new to a pattern.
            var before = form.BeforeReadings.Count < 2 ? null : Cover(patterns, form.BeforeReadings);
            var marked = before is null ? form : form with { PatternBefore = CanonicalId.FromGuid(before.Id).Value };
            if (!IsCandidate(form) || form.AfterReadings.Count < 2) return marked;
            return Cover(patterns, form.AfterReadings) is not { } found ? marked
                : marked with { Pattern = new ReadingPatternCover(CanonicalId.FromGuid(found.Id).Value, found.Name,
                    CanonicalId.FromGuid(found.Section).Value, contested.Contains(form.Word)) };
        })];

    private static GdrPattern? Cover(GuidePatternMatcher patterns, IReadOnlyList<ReadingSignature> readings) =>
        patterns.Cover([.. readings.Select(WordReadingOf)]).OrderBy(pattern => pattern.Id).FirstOrDefault();

    // A Trial Reading as the read side's reading: identity only, so every morph sits at one span.
    private static WordReading WordReadingOf(ReadingSignature reading) =>
        new([.. reading.Morphemes.Select(morpheme => new ReadingMorph(morpheme.AllomorphId ?? "", morpheme.MsaId ?? "", "", 0, 0,
            Entry: morpheme.EntryId, Kind: morpheme.IsStem ? MorphKinds.Stem : MorphKinds.Inflectional))]);

    private static bool IsCandidate(ReadingDeltaForm form) =>
        form.Classes.Contains(ReadingDeltaClasses.Doubled) || form.Classes.Contains(ReadingDeltaClasses.NewCompetingParse);
}
