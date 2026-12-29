using SIL.LCModel;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Host.Texts;

/// <summary>
/// Which Texts are evidence. Motif writes Texts of its own in the Genre "Motif", repeating words that already stand in
/// their Source, so a reader that goes over every Text of a project takes them from here. A caller that names one Text
/// by its id still reads it.
/// </summary>
public static class CountedTexts
{
    /// <summary>The id of the Genre "Motif". The id decides, never the name, which a person may translate or change.</summary>
    public static readonly Guid MotifGenreId = MotifGenre.Id;

    /// <summary>Whether <paramref name="text"/> is evidence: any Text Motif did not write and the Genre "Motif" lacks.</summary>
    public static bool Counts(IText text) => !MotifGenre.Holds(text) && !MotifGenre.Lost(text);

    /// <summary>Whether a place in <paramref name="segment"/> is evidence.</summary>
    public static bool Counts(ISegment segment) => segment.Owner?.Owner?.Owner is not IText text || Counts(text);

    /// <summary>Every Text that is evidence.</summary>
    public static IEnumerable<IText> All(LcmCache cache) =>
        cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances().Where(Counts);

    /// <summary>
    /// Every wordform of the project except one whose only places are in Texts that are not evidence and no analysis of
    /// which a person approved, since losing that reading must still be seen. A wordform that stands in no Text is
    /// included.
    /// </summary>
    public static IEnumerable<IWfiWordform> Wordforms(LcmCache cache)
    {
        var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances();
        if (cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances().All(Counts)) return wordforms;
        var onlyMotif = new HashSet<Guid>();
        var elsewhere = new HashSet<Guid>();
        foreach (var segment in cache.ServiceLocator.GetInstance<ISegmentRepository>().AllInstances())
        {
            var places = Counts(segment) ? elsewhere : onlyMotif;
            foreach (var analysis in segment.AnalysesRS)
                if (analysis.Wordform is { } wordform) places.Add(wordform.Guid);
        }
        onlyMotif.ExceptWith(elsewhere);
        return wordforms.Where(wordform =>
            !onlyMotif.Contains(wordform.Guid) || wordform.HumanApprovedAnalyses.Any());
    }
}
