using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Query;

namespace SIL.Motif.Commands.Queries;

/// <summary>The graphemes and phoneme-inventory classes FieldWorks segments and classifies a form by.</summary>
internal static class FormSegmentation
{
    private static readonly HashSet<string> SyllabicFeatureNames = new(StringComparer.OrdinalIgnoreCase)
        { "syllabic", "syl", "vowel", "voc", "vocoid" };
    private static readonly HashSet<string> MajorClassFeatureNames = new(StringComparer.OrdinalIgnoreCase)
        { "manner", "major class", "major-class", "type", "segment type", "segment-type" };
    private static readonly HashSet<string> PositiveValues = new(StringComparer.OrdinalIgnoreCase)
        { "+", "yes", "true", "vowel", "vocoid", "+syllabic", "+syl" };
    private static readonly HashSet<string> NegativeValues = new(StringComparer.OrdinalIgnoreCase)
        { "-", "no", "false", "consonant", "contoid", "-syllabic", "-syl" };

    /// <summary>The distinct grapheme codes of the phonemes in <paramref name="ws"/> (the default vernacular writing system when null); empty when the project has none.</summary>
    public static List<string> Graphemes(LcmCache cache, string? ws = null)
    {
        var graphemes = new List<string>();
        var id = ws is null ? cache.DefaultVernWs : cache.ServiceLocator.WritingSystemManager.GetWsFromStr(ws);
        if (id == 0) return graphemes;
        foreach (var set in cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS ?? Enumerable.Empty<IPhPhonemeSet>())
            foreach (var phoneme in set.PhonemesOC)
                foreach (var code in phoneme.CodesOS)
                    if (code.Representation.get_String(id)?.Text is { Length: > 0 } text && !graphemes.Contains(text))
                        graphemes.Add(text);
        return graphemes;
    }

    /// <summary>
    /// Reads the project's vowel, consonant and natural-class segment groups in <paramref name="ws"/>
    /// (the default vernacular writing system when null). Priority for vowel/consonant classification:
    /// (1) natural classes named/abbreviated V / Vowel(s) or C / Consonant(s),
    /// (2) phonological features such as <c>+syllabic</c> / <c>+vowel</c> / <c>type: vowel</c>,
    /// (3) <c>PhPhoneme.BasicIPASymbol</c> canonical IPA vowel letters.
    /// Returns <see cref="SegmentClasses.Empty"/> when the project has no phoneme classes declared.
    /// </summary>
    public static SegmentClasses Classes(LcmCache cache, string? ws = null)
    {
        var data = cache.LangProject.PhonologicalDataOA;
        if (data is null) return SegmentClasses.Empty;
        var id = ws is null ? cache.DefaultVernWs : cache.ServiceLocator.WritingSystemManager.GetWsFromStr(ws);
        if (id == 0) return SegmentClasses.Empty;

        var phonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC).ToArray();
        if (phonemes.Length == 0) return SegmentClasses.Empty;

        var codesByPhoneme = new Dictionary<Guid, List<string>>(phonemes.Length);
        var featuresByPhoneme = new Dictionary<Guid, Dictionary<Guid, Guid>>(phonemes.Length);
        foreach (var phoneme in phonemes)
        {
            var codes = new List<string>();
            foreach (var code in phoneme.CodesOS)
                if (code.Representation.get_String(id)?.Text is { Length: > 0 } text)
                    codes.Add(text.Normalize(NormalizationForm.FormC));
            codesByPhoneme[phoneme.Guid] = codes;
            featuresByPhoneme[phoneme.Guid] = ClosedValues(phoneme.FeaturesOA);
        }

        var vowels = new HashSet<string>(StringComparer.Ordinal);
        var consonants = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<IEnumerable<string>>();

        foreach (var naturalClass in data.NaturalClassesOS)
        {
            IEnumerable<IPhPhoneme> members = naturalClass switch
            {
                IPhNCSegments segments => segments.SegmentsRC.OfType<IPhPhoneme>(),
                IPhNCFeatures features => MatchByFeatures(phonemes, featuresByPhoneme, ClosedValues(features.FeaturesOA)),
                _ => [],
            };
            var memberCodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in members)
                if (codesByPhoneme.TryGetValue(member.Guid, out var codes))
                    memberCodes.UnionWith(codes);
            if (memberCodes.Count == 0) continue;
            if (memberCodes.Count >= 2) groups.Add(memberCodes);

            var abbr = BestAnalysis(naturalClass.Abbreviation);
            var name = BestAnalysis(naturalClass.Name);
            if (IsVowelClass(abbr, name)) vowels.UnionWith(memberCodes);
            else if (IsConsonantClass(abbr, name)) consonants.UnionWith(memberCodes);
        }

        if (vowels.Count == 0)
            ClassifyFromFeatures(phonemes, codesByPhoneme, vowels, consonants);

        if (vowels.Count == 0)
            ClassifyFromIpa(phonemes, codesByPhoneme, vowels, consonants);

        consonants.ExceptWith(vowels);
        return vowels.Count == 0 && consonants.Count == 0 && groups.Count == 0
            ? SegmentClasses.Empty
            : new SegmentClasses(vowels, consonants, groups);
    }

    private static void ClassifyFromFeatures(IPhPhoneme[] phonemes, Dictionary<Guid, List<string>> codesByPhoneme,
        HashSet<string> vowels, HashSet<string> consonants)
    {
        foreach (var phoneme in phonemes)
        {
            var codes = codesByPhoneme[phoneme.Guid];
            if (codes.Count == 0 || phoneme.FeaturesOA is null) continue;
            foreach (var spec in phoneme.FeaturesOA.FeatureSpecsOC.OfType<IFsClosedValue>())
            {
                if (spec.FeatureRA is null || spec.ValueRA is null) continue;
                var featureName = BestAnalysis(spec.FeatureRA.Name);
                var valueAbbr = BestAnalysis(spec.ValueRA.Abbreviation);
                var valueName = BestAnalysis(spec.ValueRA.Name);
                if (SyllabicFeatureNames.Contains(featureName))
                {
                    if (PositiveValues.Contains(valueAbbr) || PositiveValues.Contains(valueName)) vowels.UnionWith(codes);
                    else if (NegativeValues.Contains(valueAbbr) || NegativeValues.Contains(valueName)) consonants.UnionWith(codes);
                }
                else if (MajorClassFeatureNames.Contains(featureName))
                {
                    if (valueName.Equals("vowel", StringComparison.OrdinalIgnoreCase) ||
                        valueName.Equals("vocoid", StringComparison.OrdinalIgnoreCase) ||
                        valueAbbr.Equals("vowel", StringComparison.OrdinalIgnoreCase) ||
                        valueAbbr.Equals("vocoid", StringComparison.OrdinalIgnoreCase))
                        vowels.UnionWith(codes);
                    else if (valueName.Equals("consonant", StringComparison.OrdinalIgnoreCase) ||
                        valueName.Equals("contoid", StringComparison.OrdinalIgnoreCase) ||
                        valueAbbr.Equals("consonant", StringComparison.OrdinalIgnoreCase) ||
                        valueAbbr.Equals("contoid", StringComparison.OrdinalIgnoreCase))
                        consonants.UnionWith(codes);
                }
            }
        }
    }

    private static void ClassifyFromIpa(IPhPhoneme[] phonemes, Dictionary<Guid, List<string>> codesByPhoneme,
        HashSet<string> vowels, HashSet<string> consonants)
    {
        foreach (var phoneme in phonemes)
        {
            var codes = codesByPhoneme[phoneme.Guid];
            if (codes.Count == 0) continue;
            var ipa = phoneme.BasicIPASymbol?.Text;
            if (string.IsNullOrWhiteSpace(ipa)) continue;
            if (SegmentClasses.IsIpaVowel(ipa)) vowels.UnionWith(codes);
            else if (ipa.Trim().Trim('/', '[', ']').Trim() is { Length: > 0 } cleaned && Rune.IsLetter(Rune.GetRuneAt(cleaned, 0)))
                consonants.UnionWith(codes);
        }
    }

    private static IEnumerable<IPhPhoneme> MatchByFeatures(IPhPhoneme[] phonemes,
        Dictionary<Guid, Dictionary<Guid, Guid>> featuresByPhoneme, Dictionary<Guid, Guid> wanted)
    {
        if (wanted.Count == 0) return [];
        return phonemes.Where(phoneme =>
        {
            var have = featuresByPhoneme[phoneme.Guid];
            return wanted.All(pair => have.TryGetValue(pair.Key, out var value) && value == pair.Value);
        });
    }

    private static Dictionary<Guid, Guid> ClosedValues(IFsFeatStruc? structure) =>
        structure is null
            ? []
            : structure.FeatureSpecsOC.OfType<IFsClosedValue>()
                .Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null)
                .GroupBy(spec => spec.FeatureRA!.Guid)
                .ToDictionary(group => group.Key, group => group.First().ValueRA!.Guid);

    private static bool IsVowelClass(string abbr, string name) =>
        abbr.Equals("v", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("v", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("vowel", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("vowels", StringComparison.OrdinalIgnoreCase);

    private static bool IsConsonantClass(string abbr, string name) =>
        abbr.Equals("c", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("c", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("consonant", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("consonants", StringComparison.OrdinalIgnoreCase);

    private static string BestAnalysis(IMultiAccessorBase? accessor) =>
        accessor?.BestAnalysisAlternative?.Text?.Trim() ?? "";

    /// <summary>The warning that names writing systems read as single code points for want of grapheme codes.</summary>
    public static string CodePointWarning(IEnumerable<string> systems) =>
        $"shape and syllables read {string.Join(", ", systems.Order(StringComparer.Ordinal))} as single code points: the project's phonemes have no grapheme codes there, so a digraph counts as two segments.";
}
