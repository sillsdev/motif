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
    /// <summary>The forms with the pattern each doubled one fits; the forms unchanged when the Baseline holds no usable pattern.</summary>
    internal static IReadOnlyList<ReadingDeltaForm> Mark(MotifDatabase database, string projectKey, IReadOnlyList<ReadingDeltaForm> forms)
    {
        var candidates = forms.Where(IsCandidate).ToArray();
        if (candidates.Length == 0) return forms;
        try
        {
            if (new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrentEvidence(projectKey) is not { } evidence) return forms;
            if (!File.Exists(evidence.Baseline.FwDataPath) && !Directory.Exists(evidence.Baseline.FwDataPath)) return forms;
            using var reader = BaselineReadCache.Open(evidence.Baseline.FwDataPath);
            var patterns = GuidePatternMatcher.Build(reader.Cache, SIL.Motif.Commands.Queries.Subjects.GuideSubject.IndexOf(reader.Cache));
            if (patterns.Counting == 0) return forms;
            var words = candidates.Select(form => form.Word).ToArray();
            var disapproved = ApprovedMorphologyReader.ReadDisapproved(reader.Cache, ApprovedMorphologyReader.FormsOf(words));
            var contested = words.Where(word => disapproved.TryGetValue(word.Normalize(System.Text.NormalizationForm.FormD), out var rows) && rows.Count > 0)
                .ToHashSet(StringComparer.Ordinal);
            return Mark(forms, patterns, contested);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException
            or System.Text.Json.JsonException or SIL.Motif.Worker.Baselines.BaselineSummaryMissingException)
        {
            // Without a readable Baseline no pattern covers a word, so every double stays flagged.
            return forms;
        }
    }

    /// <summary>The same marking over a matcher already built: the pure rule the gate tests hold. The cover rule is <see cref="GuidePatternMatcher"/>, shared with the read side (#1467).</summary>
    /// <param name="forms">The Trial's deltas.</param>
    /// <param name="patterns">The matcher of the Guide's patterns.</param>
    /// <param name="contested">The words a person has disapproved an analysis of.</param>
    internal static IReadOnlyList<ReadingDeltaForm> Mark(IReadOnlyList<ReadingDeltaForm> forms, GuidePatternMatcher patterns, IReadOnlySet<string> contested) =>
        [.. forms.Select(form =>
        {
            if (!IsCandidate(form) || form.AfterReadings.Count < 2) return form;
            var found = patterns.Cover(form.AfterReadings.Select(WordReadingOf).ToArray()).OrderBy(pattern => pattern.Id).FirstOrDefault();
            return found is null ? form
                : form with { Pattern = new ReadingPatternCover(CanonicalId.FromGuid(found.Id).Value, found.Name,
                    CanonicalId.FromGuid(found.Section).Value, contested.Contains(form.Word)) };
        })];

    // A Trial Reading as the read side's reading: identity only, so every morph sits at one span.
    private static WordReading WordReadingOf(ReadingSignature reading) =>
        new([.. reading.Morphemes.Select(morpheme => new ReadingMorph(morpheme.AllomorphId ?? "", morpheme.MsaId ?? "", "", 0, 0,
            Entry: morpheme.EntryId, Kind: morpheme.IsStem ? MorphKinds.Stem : MorphKinds.Inflectional))]);

    private static bool IsCandidate(ReadingDeltaForm form) =>
        form.Classes.Contains(ReadingDeltaClasses.Doubled) || form.Classes.Contains(ReadingDeltaClasses.NewCompetingParse);
}
