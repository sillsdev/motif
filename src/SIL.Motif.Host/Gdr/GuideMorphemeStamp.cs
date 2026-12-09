using System.Text;
using SIL.LCModel;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// The stamp of the morphemes a pattern names: the hash of each linked analysis's category, inflection classes, slots, features and the
/// glosses of the senses that use it. A later read compares it with the analyses as they are then, so a changed feature, gloss or
/// class marks the pattern stale. The value is tagged with the algorithm, like <see cref="GuideClaimStamp"/>.
/// </summary>
public static class GuideMorphemeStamp
{
    /// <summary>The stamp of <paramref name="analyses"/> now: <c>c1:</c> and 16 lower-case hex digits, the same for any order and repeats.</summary>
    public static string Of(IEnumerable<IMoMorphSynAnalysis> analyses)
    {
        ArgumentNullException.ThrowIfNull(analyses);
        var text = new StringBuilder();
        foreach (var analysis in analyses.DistinctBy(msa => msa.Guid).OrderBy(msa => msa.Guid))
        {
            text.Append(analysis.Guid.ToString("N")).Append('|').Append(analysis.ClassName);
            switch (analysis)
            {
                case IMoStemMsa stem:
                    Add(text, "pos", stem.PartOfSpeechRA); Add(text, "class", stem.InflectionClassRA); Add(text, "features", stem.MsFeaturesOA);
                    break;
                case IMoInflAffMsa inflectional:
                    Add(text, "pos", inflectional.PartOfSpeechRA); Add(text, "features", inflectional.InflFeatsOA);
                    foreach (var slot in inflectional.SlotsRC.OrderBy(slot => slot.Guid)) Add(text, "slot", slot);
                    break;
                case IMoDerivAffMsa derivational:
                    Add(text, "from-pos", derivational.FromPartOfSpeechRA); Add(text, "to-pos", derivational.ToPartOfSpeechRA);
                    Add(text, "from-class", derivational.FromInflectionClassRA); Add(text, "to-class", derivational.ToInflectionClassRA);
                    Add(text, "from-features", derivational.FromMsFeaturesOA); Add(text, "to-features", derivational.ToMsFeaturesOA);
                    break;
                case IMoUnclassifiedAffixMsa unclassified:
                    Add(text, "pos", unclassified.PartOfSpeechRA);
                    break;
            }
            foreach (var sense in (analysis.Owner as ILexEntry)?.SensesOS.Where(sense => sense.MorphoSyntaxAnalysisRA == analysis) ?? [])
                foreach (var ws in sense.Gloss.AvailableWritingSystemIds.Order())
                    text.Append("|gloss:").Append(ws).Append('=').Append(sense.Gloss.get_String(ws).Text);
            text.Append('\n');
        }
        return GuideClaimStamp.Tagged(text.ToString());
    }

    private static void Add(StringBuilder text, string label, ICmObject? target)
    {
        if (target is null) return;
        text.Append('|').Append(label).Append(':').Append(target.Guid.ToString("N"));
        // A feature structure is owned by the analysis, so its own value is what a change shows in.
        if (target is IFsFeatStruc features) text.Append('=').Append(Describe(features));
    }

    private static string Describe(IFsFeatStruc features)
    {
        try { return features.LongName ?? ""; }
        catch (Exception exception) when (exception is InvalidOperationException or NullReferenceException) { return ""; }
    }
}
