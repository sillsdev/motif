using SIL.LCModel;
using SIL.Motif.Host.Texts;

namespace SIL.Motif.Commands.Grammar;

/// <summary>
/// What a grammar carries as patches rather than structure (measure 10), read from the lexicon and the morphological data.
/// </summary>
/// <param name="AdhocProhibitions">Ad hoc co-occurrence prohibitions, enabled or not.</param>
/// <param name="DisabledAdhocProhibitions">Of those, how many are disabled.</param>
/// <param name="Lexemes">Lexical entries in the project.</param>
/// <param name="DuplicateMsas">Analyses that LibLCM's own equality (<c>EqualsMsa</c>) finds equal to another analysis of the same entry.</param>
/// <param name="EntriesWithDuplicateMsas">Entries holding at least one such duplicate.</param>
/// <param name="ListedAlternates">Alternate forms listed on entries.</param>
/// <param name="LexemesWithAlternates">Entries listing at least one.</param>
/// <param name="MaxAlternatesPerLexeme">The most alternates one entry lists.</param>
/// <param name="MeanAlternatesPerLexeme">Alternates per entry, over all entries.</param>
/// <param name="ClasslessEntries">Stems with no inflection class where an affix is restricted by class, as the Overview counts them.</param>
internal sealed record StructureDebt(int AdhocProhibitions, int DisabledAdhocProhibitions, int Lexemes, int DuplicateMsas,
    int EntriesWithDuplicateMsas, int ListedAlternates, int LexemesWithAlternates, int MaxAlternatesPerLexeme,
    double MeanAlternatesPerLexeme, int ClasslessEntries);

/// <summary>Reads <see cref="StructureDebt"/> from one LibLCM project.</summary>
internal static class GrammarStructureDebtReader
{
    internal static StructureDebt Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var prohibitions = cache.LangProject.MorphologicalDataOA?.AdhocCoProhibitionsOC.ToArray() ?? [];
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
