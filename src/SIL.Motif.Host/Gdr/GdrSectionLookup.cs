using SIL.LCModel;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Host.Gdr;

/// <summary>Finds a Grammar Guide section by the id a person or an agent gives.</summary>
public static class GdrSectionLookup
{
    /// <summary>The Guide section <paramref name="id"/> (a section number or a canonical id) names, or null; a pattern item is never one.</summary>
    public static ICmPossibility? FindSection(LcmCache cache, string id)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return GdrSectionSupport.FindAny(cache, id.Trim());
    }
}
