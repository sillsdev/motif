using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Detects listed forms or variant entries added by a Draft whose bare form gets multiple readings differing only
/// in values of one inflection feature because the entry itself names no value for that feature.
/// </summary>
/// <remarks>
/// Advisory only: some syncretic forms really are identical across cases or other values of one feature.
/// </remarks>
internal static class BareListedFormReadings
{
    /// <summary>Feature values read from one bare-form reading.</summary>
    internal sealed record ReadingFeatures(IReadOnlyDictionary<string, Guid> Values);

    /// <summary>Pure decision over one entry's bare-form readings.</summary>
    /// <returns>The single differing feature path and its distinct sorted value ids, or null.</returns>
    internal static (string FeaturePath, IReadOnlyList<Guid> ValueIds, int ReadingCount)? Analyze(
        IReadOnlySet<string> entryFeatures,
        IReadOnlyList<ReadingFeatures> readings)
    {
        if (readings.Count < 2) return null;
        if (readings.Any(r => r.Values.Count == 0)) return null;

        var allFeatures = readings.SelectMany(r => r.Values.Keys).Distinct(StringComparer.Ordinal).ToArray();
        var differing = new List<(string Path, IReadOnlyList<Guid> Values)>();
        foreach (var path in allFeatures)
        {
            var seen = new HashSet<Guid>();
            var hasMissing = false;
            foreach (var reading in readings)
            {
                if (reading.Values.TryGetValue(path, out var value)) seen.Add(value);
                else hasMissing = true;
            }
            if (hasMissing || seen.Count > 1)
                differing.Add((path, [.. seen.Order()]));
        }

        if (differing.Count != 1) return null;
        var (featurePath, values) = differing[0];
        if (values.Count < 2) return null;
        if (entryFeatures.Contains(featurePath)) return null;
        return (featurePath, values, readings.Count);
    }

    /// <summary>Finds unmarked listed forms and variant entries among the words already parsed on the after side.</summary>
    public static IReadOnlyList<CheckUnmarkedVariant> Find(
        LcmCache cache,
        Proposal proposal,
        LowercasePass casing,
        IReadOnlyDictionary<string, CheckCommand.Answer> after)
    {
        var candidates = CandidateEntries(cache, proposal);
        if (candidates.Count == 0) return [];

        var objects = cache.ServiceLocator.ObjectRepository;
        T? FindObject<T>(string? id) where T : class, ICmObject =>
            Guid.TryParse(id, out var guid) && objects.TryGetObject(guid, out var found) ? found as T : null;

        var results = new List<CheckUnmarkedVariant>();
        var emitted = new HashSet<(Guid Entry, string FormD)>();
        foreach (var (entry, formText) in candidates)
        {
            var formD = formText.Trim().Normalize(NormalizationForm.FormD);
            if (formD.Length == 0 || !emitted.Add((entry.Guid, formD))) continue;

            var (direct, lowered) = casing.AnswersFor(formD, key => after.GetValueOrDefault(key),
                answer => answer.Readings.Count > 0);
            var answer = lowered is { Readings.Count: > 0 } ? lowered : direct;
            if (answer is not { Readings.Count: >= 2 }) continue;

            var bareReadings = new List<ReadingFeatures>();
            foreach (var reading in answer.Readings)
            {
                if (reading.Analysis is not { Morphs.Count: > 0 } analysis) continue;
                if (!IsBareFormReading(cache, entry, analysis, FindObject<ICmObject>)) continue;
                var values = new Dictionary<string, Guid>(StringComparer.Ordinal);
                foreach (var morph in analysis.Morphs)
                {
                    var msa = FindObject<IMoMorphSynAnalysis>(morph.Msa);
                    switch (msa)
                    {
                        case IMoStemMsa stem:
                            CollectClosed(stem.MsFeaturesOA, "", values);
                            break;
                        case IMoInflAffMsa infl:
                            CollectClosed(infl.InflFeatsOA, "", values);
                            break;
                    }
                    if (FindObject<ILexEntryInflType>(morph.InflType) is { } inflType)
                        CollectClosed(inflType.InflFeatsOA, "", values);
                }
                bareReadings.Add(new ReadingFeatures(values));
            }

            if (bareReadings.Count < 2) continue;
            var entryFeatures = EntryFeatures(entry);
            if (Analyze(entryFeatures, bareReadings) is not { } found) continue;

            var featureName = FormatFeaturePath(objects, found.FeaturePath);
            var valueNames = found.ValueIds
                .Select(id => FormatFeatureValue(objects, id))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            var displayWord = formText.Trim().Normalize(NormalizationForm.FormC);
            results.Add(new CheckUnmarkedVariant(
                displayWord, featureName, valueNames, found.ReadingCount, CanonicalId.FromGuid(entry.Guid).Value));
        }

        return results
            .OrderBy(r => r.Word, StringComparer.Ordinal)
            .ThenBy(r => r.Feature, StringComparer.Ordinal)
            .ThenBy(r => r.EntryId, StringComparer.Ordinal)
            .ToArray();
    }

    private static List<(ILexEntry Entry, string Form)> CandidateEntries(LcmCache cache, Proposal proposal)
    {
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var list = new List<(ILexEntry Entry, string Form)>();
        var seenEntries = new HashSet<Guid>();

        void AddEntry(ILexEntry entry, bool includeAllAlts)
        {
            if (entry.DoNotUseForParsing) return;
            if (entry.LexemeFormOA is { IsAbstract: false } lexeme)
            {
                var text = lexeme.Form.VernacularDefaultWritingSystem?.Text;
                if (!string.IsNullOrWhiteSpace(text))
                    list.Add((entry, text));
            }
            if (includeAllAlts)
            {
                foreach (var alt in entry.AlternateFormsOS)
                {
                    if (alt.IsAbstract) continue;
                    var text = alt.Form.VernacularDefaultWritingSystem?.Text;
                    if (!string.IsNullOrWhiteSpace(text))
                        list.Add((entry, text));
                }
            }
        }

        foreach (var op in proposal.Operations)
        {
            if (op.Kind == LexDbEntriesOperationKinds.Create && op.EntityId is { } createdId &&
                entries.TryGetObject(createdId.ToGuid(), out var created))
            {
                if (seenEntries.Add(created.Guid)) AddEntry(created, includeAllAlts: true);
            }
            else if (op.Kind == VariantRefCreateOperationKinds.Create && op.Target is { } variantTarget &&
                     entries.TryGetObject(variantTarget.ToGuid(), out var variantEntry))
            {
                if (seenEntries.Add(variantEntry.Guid)) AddEntry(variantEntry, includeAllAlts: true);
            }
            else if (op.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm && op.Target is { } lexemeTarget &&
                     entries.TryGetObject(lexemeTarget.ToGuid(), out var lexemeEntry))
            {
                if (seenEntries.Add(lexemeEntry.Guid)) AddEntry(lexemeEntry, includeAllAlts: false);
            }
            else if (op.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms &&
                     op.Target is { } altTarget && op.EntityId is { } altId &&
                     entries.TryGetObject(altTarget.ToGuid(), out var altEntry))
            {
                if (altEntry.DoNotUseForParsing) continue;
                if (altEntry.AlternateFormsOS.FirstOrDefault(f => f.Guid == altId.ToGuid()) is { IsAbstract: false } altForm)
                {
                    var text = altForm.Form.VernacularDefaultWritingSystem?.Text;
                    if (!string.IsNullOrWhiteSpace(text))
                        list.Add((altEntry, text));
                }
            }
        }
        return list;
    }

    private static bool IsBareFormReading(
        LcmCache cache,
        ILexEntry entry,
        ParseAnalysis analysis,
        Func<string?, ICmObject?> find)
    {
        var hasEntryForm = false;
        foreach (var morph in analysis.Morphs)
        {
            if (morph.GuessedString is not null) return false;
            var form = find(morph.Form) as IMoForm;
            var msa = find(morph.Msa) as IMoMorphSynAnalysis;
            if (form?.Owner?.Guid == entry.Guid)
            {
                hasEntryForm = true;
                continue;
            }
            // Only zero/null inflectional affixes may accompany the bare form.
            if (msa is IMoInflAffMsa && form is IMoAffixAllomorph affix && IsZeroForm(cache, affix))
                continue;
            return false;
        }
        return hasEntryForm;
    }

    private static bool IsZeroForm(LcmCache cache, IMoAffixAllomorph form)
    {
        foreach (var ws in cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems)
        {
            var text = form.Form.get_String(ws.Handle).Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.Trim() is not ("0" or "∅" or "Ø")) return false;
        }
        return true;
    }

    private static HashSet<string> EntryFeatures(ILexEntry entry)
    {
        var features = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msa in entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>())
            CollectFeaturePaths(msa.MsFeaturesOA, "", features);
        foreach (var entryRef in entry.EntryRefsOS.Where(r => r.RefType == LexEntryRefTags.krtVariant))
            foreach (var inflType in entryRef.VariantEntryTypesRS.OfType<ILexEntryInflType>())
                CollectFeaturePaths(inflType.InflFeatsOA, "", features);
        return features;
    }

    private static void CollectClosed(IFsFeatStruc? structure, string prefix, Dictionary<string, Guid> values)
    {
        if (structure is null) return;
        foreach (var spec in structure.FeatureSpecsOC)
        {
            if (spec.FeatureRA is null) continue;
            var path = prefix + spec.FeatureRA.Guid.ToString("D");
            if (spec is IFsClosedValue { ValueRA: { } value })
                values[path] = value.Guid;
            else if (spec is IFsComplexValue { ValueOA: IFsFeatStruc nested })
                CollectClosed(nested, path + "/", values);
        }
    }

    private static void CollectFeaturePaths(IFsFeatStruc? structure, string prefix, HashSet<string> paths)
    {
        if (structure is null) return;
        foreach (var spec in structure.FeatureSpecsOC)
        {
            if (spec.FeatureRA is null) continue;
            var path = prefix + spec.FeatureRA.Guid.ToString("D");
            if (spec is IFsClosedValue { ValueRA: not null })
                paths.Add(path);
            else if (spec is IFsComplexValue { ValueOA: IFsFeatStruc nested })
                CollectFeaturePaths(nested, path + "/", paths);
        }
    }

    private static string FormatFeaturePath(ICmObjectRepository objects, string path) =>
        string.Join('.', path.Split('/').Select(part =>
            objects.TryGetObject(Guid.Parse(part), out var obj) && obj is IFsFeatDefn feat
                ? FirstNonBlank(feat.Name.BestAnalysisAlternative.Text, feat.Abbreviation.BestAnalysisAlternative.Text, feat.ShortName)
                : part));

    private static string FormatFeatureValue(ICmObjectRepository objects, Guid valueId) =>
        objects.TryGetObject(valueId, out var obj) && obj is IFsSymFeatVal val
            ? FirstNonBlank(val.Abbreviation.BestAnalysisAlternative.Text, val.Name.BestAnalysisAlternative.Text, val.ShortName)
            : valueId.ToString("D");

    private static string FirstNonBlank(string? first, string? second, string fallback) =>
        !string.IsNullOrWhiteSpace(first) ? first
        : !string.IsNullOrWhiteSpace(second) ? second
        : fallback;
}
