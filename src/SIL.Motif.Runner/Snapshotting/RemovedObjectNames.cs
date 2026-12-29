using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>What a linguist calls an object, for a message that says it would be removed.</summary>
internal static class RemovedObjectNames
{
    public static string Of(ICmObject item) => item switch
    {
        ILexEntry entry => "entry " + Quoted(entry.HeadWord?.Text),
        ILexSense sense => "sense " + Quoted(SenseRemoval.Gloss(sense)) + Under(sense),
        ILexExampleSentence example => "example " + Quoted(example.Example.BestVernacularAlternative?.Text) + Under(example),
        IMoForm form => "allomorph " + Quoted(form.Form.BestVernacularAlternative?.Text) + Under(form),
        IMoMorphSynAnalysis info => "grammatical info" + Under(info),
        ILexEntryRef link => "variant or complex form link" + Under(link),
        ILexReference relation => "lexical relation " +
            Quoted(relation.OwnerOfClass<ILexRefType>()?.Name.BestAnalysisAlternative?.Text),
        IWfiWordform word => "word " + Quoted(word.Form.BestVernacularAlternative?.Text),
        IWfiAnalysis or IWfiMorphBundle or IWfiGloss => "word analysis data" + Under(item),
        IPartOfSpeech category => "category " + Quoted(category.Name.BestAnalysisAlternative?.Text),
        IMoInflAffixTemplate template => "template " + Quoted(template.Name.BestAnalysisAlternative?.Text),
        IMoInflAffixSlot slot => "slot " + Quoted(slot.Name.BestAnalysisAlternative?.Text),
        IPhSegmentRule rule => "rule " + Quoted(rule.Name.BestAnalysisAlternative?.Text),
        ICmPossibility possibility => "list item " + Quoted(possibility.Name.BestAnalysisAlternative?.Text),
        ITextTag => "text tag" + In(item),
        ISegment => "sentence" + In(item),
        _ => item.ClassName + Under(item) + In(item),
    };

    // The nearest owner a linguist knows by name; empty when there is none.
    private static string Under(ICmObject item)
    {
        for (var above = item.Owner; above is not null; above = above.Owner)
            if (above is ILexEntry or ILexSense or IWfiWordform)
                return " of " + Of(above);
        return "";
    }

    private static string In(ICmObject item)
    {
        for (ICmObject? each = item; each is not null; each = each.Owner)
        {
            var text = each is IDsConstChart chart ? chart.BasedOnRA : each as IStText;
            if (text?.Owner is IText owner)
                return " in Text " + Quoted(owner.Name.BestAnalysisVernacularAlternative?.Text);
        }
        return "";
    }

    private static string Quoted(string? name) =>
        string.IsNullOrEmpty(name) || name.StartsWith("***", StringComparison.Ordinal) ? "(unnamed)" : "'" + name + "'";
}
