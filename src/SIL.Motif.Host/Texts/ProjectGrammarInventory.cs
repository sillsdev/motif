using SIL.LCModel;

namespace SIL.Motif.Host.Texts;

/// <summary>Counts lexical entries, stem lexemes, and grammar rules in one saved project model.</summary>
/// <param name="LexemeCount">The number of lexical entries.</param>
/// <param name="StemLexemeCount">The number of entries whose lexeme form is a stem allomorph.</param>
/// <param name="AffixFormCount">The number of distinct affix allomorph forms (an affix morpheme with two forms counts twice).</param>
/// <param name="CompoundRuleCount">The number of compound rules.</param>
/// <param name="PhonologicalRuleCount">The number of phonological rules.</param>
public sealed record ProjectGrammarInventory(int LexemeCount, int StemLexemeCount, int AffixFormCount,
    int CompoundRuleCount, int PhonologicalRuleCount)
{
    /// <summary>The sum of the three counts, for the grammar check's single inventory figure.</summary>
    public int RuleCount => AffixFormCount + CompoundRuleCount + PhonologicalRuleCount;
}

/// <summary>Reads the grammar inventory shared by project summaries and grammar checks.</summary>
public static class ProjectGrammarInventoryReader
{
    /// <summary>Counts lexical entries, stem lexemes, and grammar rules in the supplied cache.</summary>
    public static ProjectGrammarInventory Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var entryRepository = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var entries = entryRepository.AllInstances().ToArray();
        var affixForms = entries
            .SelectMany(entry => entry.AlternateFormsOS.OfType<IMoAffixAllomorph>()
                .Concat(entry.LexemeFormOA is IMoAffixAllomorph allomorph ? [allomorph] : []))
            .Select(form => form.Guid).Distinct().Count();
        return new ProjectGrammarInventory(entryRepository.Count,
            entries.Count(entry => entry.LexemeFormOA is IMoStemAllomorph), affixForms,
            cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Count,
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Count);
    }
}
