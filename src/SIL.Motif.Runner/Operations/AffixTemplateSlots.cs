using SIL.LCModel;

namespace SIL.Motif.Runner.Operations;

/// <summary>Whether an affix template holds any affix position; the parser skips one that holds none.</summary>
public static class AffixTemplateSlots
{
    /// <summary>True when every slot list of <paramref name="template"/> is empty.</summary>
    public static bool None(IMoInflAffixTemplate template) =>
        template.PrefixSlotsRS.Count == 0 && template.SuffixSlotsRS.Count == 0 && template.SlotsRS.Count == 0 &&
        template.ProcliticSlotsRS.Count == 0 && template.EncliticSlotsRS.Count == 0;
}
