using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Texts;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Grammar;

/// <summary>Reads <see cref="StructureDebt"/> and its itemized report from one LibLCM project.</summary>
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

    internal static GrammarStructureDebtResponse ReadItems(LcmCache cache, string projectName)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().ToArray();
        var (distinctGlosses, sharedGlosses) = ReadSharedGlosses(cache, entries);
        var oneMemberClasses = ReadOneMemberClasses(cache);
        var classlessEntries = ReadClasslessEntries(cache);
        var entriesPerGloss = distinctGlosses == 0 ? 0 : Math.Round((double)entries.Length / distinctGlosses, 3);
        var counts = new GrammarStructureDebtCounts(entries.Length, distinctGlosses, entriesPerGloss,
            sharedGlosses.Count, oneMemberClasses.Count, classlessEntries.Count);
        return new GrammarStructureDebtResponse(GrammarStructureDebtSchema.Id, projectName, counts,
            sharedGlosses, oneMemberClasses, classlessEntries);
    }

    private static (int DistinctGlosses, IReadOnlyList<SharedGlossItem> Shared) ReadSharedGlosses(
        LcmCache cache, IReadOnlyList<ILexEntry> entries)
    {
        var byGloss = new Dictionary<string, Dictionary<Guid, StructureDebtEntryRef>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var entryRef = new StructureDebtEntryRef(CanonicalId.FromGuid(entry.Guid).Value,
                OutputText.Nfc(entry.HeadWord?.Text ?? string.Empty));
            foreach (var sense in entry.SensesOS)
            {
                var raw = TextOf(cache, sense.Gloss).Trim();
                if (raw.Length == 0) continue;
                var key = raw.Normalize(NormalizationForm.FormD);
                if (!byGloss.TryGetValue(key, out var group))
                    byGloss[key] = group = new Dictionary<Guid, StructureDebtEntryRef>();
                group.TryAdd(entry.Guid, entryRef);
            }
        }
        var shared = byGloss
            .Where(pair => pair.Value.Count >= 2)
            .Select(pair => new SharedGlossItem(
                OutputText.Nfc(pair.Key),
                pair.Value.Count,
                pair.Value.Values
                    .OrderBy(item => item.Headword, StringComparer.Ordinal)
                    .ThenBy(item => item.EntryId, StringComparer.Ordinal)
                    .ToArray()))
            .OrderByDescending(item => item.EntryCount)
            .ThenBy(item => item.Gloss, StringComparer.Ordinal)
            .ToArray();
        return (byGloss.Count, shared);
    }

    private static IReadOnlyList<OneMemberInflectionClassItem> ReadOneMemberClasses(LcmCache cache)
    {
        var membersByClass = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var msa in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances())
        {
            if (msa.InflectionClassRA is not { } stemClass || msa.Owner is not ILexEntry entry) continue;
            for (ICmObject? owner = stemClass; owner is IMoInflClass current; owner = current.Owner)
            {
                if (!membersByClass.TryGetValue(current.Guid, out var members))
                    membersByClass[current.Guid] = members = [];
                members.Add(entry.Guid);
            }
        }
        var entryRepository = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var items = new List<OneMemberInflectionClassItem>();
        foreach (var inflectionClass in cache.ServiceLocator.GetInstance<IMoInflClassRepository>().AllInstances())
        {
            if (!membersByClass.TryGetValue(inflectionClass.Guid, out var members) || members.Count != 1) continue;
            var entry = entryRepository.GetObject(members.First());
            items.Add(new OneMemberInflectionClassItem(
                CanonicalId.FromGuid(inflectionClass.Guid).Value,
                OutputText.Nfc(TextOf(cache, inflectionClass.Name)),
                OutputText.Nfc(CategoryOf(cache, inflectionClass)),
                CanonicalId.FromGuid(entry.Guid).Value,
                OutputText.Nfc(entry.HeadWord?.Text ?? string.Empty)));
        }
        return items
            .OrderBy(item => item.Category, StringComparer.Ordinal)
            .ThenBy(item => item.ClassName, StringComparer.Ordinal)
            .ThenBy(item => item.ClassId, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<ClasslessEntryItem> ReadClasslessEntries(LcmCache cache) =>
        UntaggedStemReader.ReadAll(cache)
            .Select(item => new ClasslessEntryItem(
                CanonicalId.FromGuid(item.EntryId).Value,
                OutputText.Nfc(item.Headword),
                OutputText.Nfc(item.Category),
                item.RestrictedAffixes))
            .OrderByDescending(item => item.RestrictedAffixes)
            .ThenBy(item => item.Headword, StringComparer.Ordinal)
            .ThenBy(item => item.EntryId, StringComparer.Ordinal)
            .ToArray();

    private static string CategoryOf(LcmCache cache, IMoInflClass inflectionClass)
    {
        for (ICmObject? owner = inflectionClass.Owner; owner is not null; owner = owner.Owner)
            if (owner is IPartOfSpeech category)
                return TextOf(cache, category.Name);
        return string.Empty;
    }

    private static string TextOf(LcmCache cache, IMultiAccessorBase? accessor)
    {
        if (accessor is null) return string.Empty;
        var text = WritingSystemTextReader.BestAnalysis(cache, accessor).Text;
        return text.Length > 0 ? text : WritingSystemTextReader.First(cache, accessor).Text;
    }
}
