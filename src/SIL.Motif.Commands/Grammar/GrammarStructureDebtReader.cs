using SIL.Motif.Contract.Responses;
using SIL.LCModel;
using SIL.Motif.Host.Texts;

namespace SIL.Motif.Commands.Grammar;

/// <summary>Reads <see cref="StructureDebt"/> from one LibLCM project.</summary>
internal static class GrammarStructureDebtReader
{
    internal static IMoAdhocProhib[] AdHocProhibitions(LcmCache cache) =>
        cache.LangProject.MorphologicalDataOA?.AdhocCoProhibitionsOC.ToArray() ?? [];

    internal static StructureDebt Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var prohibitions = AdHocProhibitions(cache);
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().ToArray();
        int duplicates = 0, entriesWithDuplicates = 0, alternates = 0, withAlternates = 0, maxAlternates = 0;
        foreach (var entry in entries)
        {
            var kept = new List<IMoMorphSynAnalysis>();
            var extra = 0;
            foreach (var msa in entry.MorphoSyntaxAnalysesOC)
            {
                if (kept.Any(other => other.ClassID == msa.ClassID && other.EqualsMsa(msa))) extra++;
                else kept.Add(msa);
            }
            duplicates += extra;
            if (extra > 0) entriesWithDuplicates++;
            var listed = entry.AlternateFormsOS.Count;
            alternates += listed;
            if (listed > 0) withAlternates++;
            maxAlternates = Math.Max(maxAlternates, listed);
        }
        return new StructureDebt(prohibitions.Length, prohibitions.Count(item => item.Disabled), entries.Length, duplicates,
            entriesWithDuplicates, alternates, withAlternates, maxAlternates,
            entries.Length == 0 ? 0 : Math.Round((double)alternates / entries.Length, 3), UntaggedStemReader.Read(cache).Count);
    }
}
