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
    public static string Of(IEnumerable<IMoMorphSynAnalysis> analyses, IReadOnlyList<string> glossWs)
    {
        ArgumentNullException.ThrowIfNull(analyses);
        ArgumentNullException.ThrowIfNull(glossWs);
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
                foreach (var id in glossWs.Order(StringComparer.Ordinal))
                {
                    var ws = sense.Cache.WritingSystemFactory.GetWsFromStr(id);
                    if (ws != 0 && sense.Gloss.AvailableWritingSystemIds.Contains(ws))
                        text.Append("|gloss:").Append(id).Append('=').Append(NormaliseGloss(sense.Gloss.get_String(ws).Text));
                }
            text.Append('\n');
        }
        return GuideClaimStamp.Tagged(text.ToString());
    }

    /// <summary>The writing systems the glosses of the senses that use <paramref name="analyses"/> are in now, sorted: what a new stamp covers.</summary>
    public static IReadOnlyList<string> GlossWritingSystems(IEnumerable<IMoMorphSynAnalysis> analyses)
    {
        ArgumentNullException.ThrowIfNull(analyses);
        return [.. analyses.DistinctBy(msa => msa.Guid)
            .SelectMany(msa => (msa.Owner as ILexEntry)?.SensesOS.Where(sense => sense.MorphoSyntaxAnalysisRA == msa) ?? [])
            .SelectMany(sense => sense.Gloss.AvailableWritingSystemIds.Where(ws => !string.IsNullOrWhiteSpace(sense.Gloss.get_String(ws).Text))
                .Select(ws => sense.Cache.WritingSystemFactory.GetStrFromWs(ws)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    // NFC, trimmed, internal whitespace collapsed; case is kept because a gloss label's case can be a real change.
    private static string NormaliseGloss(string? text) =>
        string.Join(' ', (text ?? "").Normalize(NormalizationForm.FormC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void Add(StringBuilder text, string label, ICmObject? target)
    {
        if (target is null) return;
        text.Append('|').Append(label).Append(':').Append(target.Guid.ToString("N"));
        // A feature structure is owned by the analysis, so its own value is what a change shows in.
        if (target is IFsFeatStruc features) text.Append('=').Append(Describe(features));
    }

    // Guids, not names: the stamp must not depend on interface language or labels.
    private static string Describe(IFsFeatStruc features)
    {
        var parts = new List<string>();
        foreach (var spec in features.FeatureSpecsOC)
        {
            var feature = spec.FeatureRA?.Guid.ToString("N") ?? "";
            parts.Add(spec switch
            {
                IFsClosedValue closed => feature + ":" + (closed.ValueRA?.Guid.ToString("N") ?? ""),
                IFsComplexValue complex => feature + ":{" + (complex.ValueOA is IFsFeatStruc inner ? Describe(inner) : "") + "}",
                IFsOpenValue open => feature + ":" + (open.Value?.BestAnalysisAlternative?.Text ?? ""),
                _ => feature + ":" + spec.ClassName,
            });
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join(",", parts);
    }
}
