using System.Text;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads the forms, graphemes and word parses a query side shows from one project copy, and never writes.</summary>
internal static class SideCacheReader
{
    /// <summary>One lexicon form, whether its spelling is a word of the project, and how often that word occurs in its Texts.</summary>
    public sealed record SideForm(QueryForm Form, bool IsWord, int Tokens);

    /// <summary>The forms of the lexicon, the project's graphemes, and its phoneme-inventory classes.</summary>
    public sealed record Side(IReadOnlyList<SideForm> Rows, IReadOnlyList<string> Graphemes, SegmentClasses? Classes = null);

    public static Side Read(LcmCache cache)
    {
        var words = ReadWords(cache);
        var graphemes = ReadGraphemes(cache);
        var classes = FormSegmentation.Classes(cache);
        var rows = new List<SideForm>();
        foreach (var form in ReadForms(cache))
        {
            var found = words.TryGetValue(form.Form.Normalize(NormalizationForm.FormC), out var tokens);
            rows.Add(new SideForm(form with { Tokens = tokens > 0 ? tokens : null }, found, tokens));
        }
        return new Side(rows, graphemes, classes);
    }

    // Every variant type of the reference, by name, as one "; "-joined value; "untyped" when it has none.
    private static string VariantTypes(LcmCache cache, ILexEntryRef reference) =>
        reference.VariantEntryTypesRS.Count == 0 ? "untyped"
            : string.Join("; ", reference.VariantEntryTypesRS.Select(type => Name(cache, type)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    private static string Vernacular(LcmCache cache, IMultiAccessorBase text)
    {
        var chosen = text.get_String(cache.DefaultVernWs)?.Text;
        return chosen is { Length: > 0 } ? chosen : WritingSystemTextReader.First(cache, text).Text;
    }

    private static string Name(LcmCache cache, ICmPossibility? item) =>
        item is null ? "" : WritingSystemTextReader.BestAnalysis(cache, item.Name).Text;

    private static string Abbreviation(LcmCache cache, ICmPossibility? item) =>
        item is null ? "" : WritingSystemTextReader.BestAnalysis(cache, item.Abbreviation).Text is { Length: > 0 } abbreviation
            ? abbreviation : Name(cache, item);

    private static IEnumerable<IPartOfSpeech?> Categories(IMoMorphSynAnalysis msa) => msa switch
    {
        IMoStemMsa stem => [stem.PartOfSpeechRA],
        IMoInflAffMsa inflectional => [inflectional.PartOfSpeechRA],
        IMoDerivAffMsa derivational => [derivational.FromPartOfSpeechRA],
        IMoDerivStepMsa step => [step.PartOfSpeechRA],
        IMoUnclassifiedAffixMsa unclassified => [unclassified.PartOfSpeechRA],
        _ => [],
    };

    private static List<QueryForm> ReadForms(LcmCache cache)
    {
        var rows = new List<QueryForm>();
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .OrderBy(entry => entry.Guid).ToList();
        string LexemeForm(ILexEntry entry) => entry.LexemeFormOA is { } lexeme ? Vernacular(cache, lexeme.Form) : "";
        IReadOnlyList<string> Environments(IMoForm form) => form is IMoStemAllomorph stem
            ? [.. stem.PhoneEnvRC.Select(env => env.StringRepresentation?.Text ?? "").Where(text => text.Length > 0)]
            : form is IMoAffixAllomorph affix
                ? [.. affix.PhoneEnvRC.Select(env => env.StringRepresentation?.Text ?? "").Where(text => text.Length > 0)]
                : [];
        IReadOnlyList<string> CategoriesOf(ILexEntry entry) =>
            [.. entry.MorphoSyntaxAnalysesOC.SelectMany(Categories).OfType<IPartOfSpeech>()
                .Select(category => Abbreviation(cache, category)).Where(text => text.Length > 0).Distinct(StringComparer.Ordinal)];
        var variantEntries = new HashSet<Guid>();
        foreach (var entry in entries)
        {
            var references = entry.EntryRefsOS.Where(reference => reference.RefType == LexEntryRefTags.krtVariant).ToList();
            var categories = CategoriesOf(entry);
            if (references.Count > 0 && entry.LexemeFormOA is { } variant)
            {
                variantEntries.Add(entry.Guid);
                var form = Vernacular(cache, variant.Form);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var reference in references)
                    foreach (var component in reference.ComponentLexemesRS)
                    {
                        var main = component as ILexEntry ?? component.OwnerOfClass<ILexEntry>();
                        var basis = LexemeForm(main);
                        if (form.Length == 0 || basis.Length == 0 || !seen.Add(basis)) continue;
                        rows.Add(new QueryForm(CanonicalId.FromGuid(variant.Guid).Value + "@" + CanonicalId.FromGuid(main.Guid).Value, form, basis, "variant",
                            CanonicalId.FromGuid(entry.Guid).Value, MorphType(cache, variant), VariantTypes(cache, reference),
                            Environments(variant), categories));
                    }
            }
        }
        foreach (var entry in entries)
        {
            if (entry.LexemeFormOA is not { } lexeme) continue;
            var basis = Vernacular(cache, lexeme.Form);
            if (basis.Length == 0) continue;
            var entryId = CanonicalId.FromGuid(entry.Guid).Value;
            var categories = CategoriesOf(entry);
            if (!variantEntries.Contains(entry.Guid))
                rows.Add(new QueryForm(CanonicalId.FromGuid(lexeme.Guid).Value, basis, basis, "lexeme", entryId,
                    MorphType(cache, lexeme), "", Environments(lexeme), categories));
            foreach (var alternate in entry.AlternateFormsOS)
            {
                var form = Vernacular(cache, alternate.Form);
                if (form.Length == 0) continue;
                rows.Add(new QueryForm(CanonicalId.FromGuid(alternate.Guid).Value, form, basis, "alternate", entryId,
                    MorphType(cache, alternate), "", Environments(alternate), categories));
            }
        }
        return rows;
    }

    private static string MorphType(LcmCache cache, IMoForm form) =>
        Name(cache, form.MorphTypeRA).ToLowerInvariant().Replace(' ', '-');

    private static List<string> ReadGraphemes(LcmCache cache) => FormSegmentation.Graphemes(cache);

    private static Dictionary<string, int> ReadWords(LcmCache cache)
    {
        var tokens = new Dictionary<Guid, int>();
        foreach (var text in cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances())
            foreach (var paragraph in text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? Enumerable.Empty<IStTxtPara>())
                foreach (var occurrence in SegmentServices.GetAnalysisOccurrences(paragraph))
                {
                    var wordform = occurrence.Analysis switch
                    {
                        IWfiGloss gloss => (IWfiWordform)gloss.Owner.Owner,
                        IWfiAnalysis analysis => (IWfiWordform)analysis.Owner,
                        IWfiWordform bare => bare,
                        _ => null,
                    };
                    if (wordform is not null) tokens[wordform.Guid] = tokens.GetValueOrDefault(wordform.Guid) + 1;
                }
        var words = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().OrderBy(word => word.Guid))
        {
            var form = WritingSystemTextReader.First(cache, wordform.Form).Text.Normalize(NormalizationForm.FormC);
            if (form.Length == 0) continue;
            words[form] = Math.Max(words.GetValueOrDefault(form), tokens.GetValueOrDefault(wordform.Guid));
        }
        return words;
    }
}
