using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// A complex form a Draft adds without <c>abstract</c> that the grammar already builds from its components, so the
/// parser reads its word twice. The advice is to make it abstract, which removes the entry's own reading, so anything
/// in doubt is not warned about.
/// </summary>
internal static class AlreadyBuiltWords
{
    internal const string Phrase = "phrase";
    internal const string NoDefaultVernacularForm = "no-default-vernacular-form";
    internal const string AbstractComponent = "abstract-component";
    internal const string OverLimit = "over-limit";
    internal const string CategoryUnknown = "category-unknown";
    internal const string RelatedCategory = "related-category";

    /// <summary>A complex form the Draft adds whose lexeme form the parser reads.</summary>
    /// <param name="Form">The lexeme form in the default vernacular, or what names the entry when it has none.</param>
    /// <param name="Entry">The new entry.</param>
    /// <param name="Components">The entry of each component, once per component; a sense counts as its entry.</param>
    /// <param name="NotJudged">Why the word is not parsed, or null when it is.</param>
    internal sealed record Added(string Form, ILexEntry Entry, IReadOnlyList<ILexEntry> Components, string? NotJudged);

    internal enum Role { Stem, Inflectional, Derivational, Other }

    /// <summary>One morpheme of a reading; <paramref name="Category"/> is a stem's, or the one a derivational affix makes.</summary>
    internal sealed record Morpheme(Guid Entry, Role Role, Guid? Category);

    internal enum Judgement { NotBuilt, Built, CategoryUnknown, RelatedCategory }

    /// <summary>
    /// Built when the reading holds every component, as often as it is named, only inflectional affixes besides, and
    /// gives the word the new entry's category. Order is not compared, since a prefix precedes its stem.
    /// </summary>
    public static Judgement Judge(Guid newEntry, IReadOnlyList<Guid> components, Guid? category,
        IReadOnlyList<Morpheme> reading, Func<Guid, Guid, bool>? related = null)
    {
        if (reading.Any(morpheme => morpheme.Entry == newEntry)) return Judgement.NotBuilt;
        var wanted = components.GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        foreach (var morpheme in reading)
        {
            if (wanted.GetValueOrDefault(morpheme.Entry) > 0) wanted[morpheme.Entry]--;
            else if (morpheme.Role != Role.Inflectional) return Judgement.NotBuilt;
        }
        if (wanted.Values.Any(left => left > 0)) return Judgement.NotBuilt;
        var made = CategoryOf(reading);
        return category is null || made is null ? Judgement.CategoryUnknown
            : made == category ? Judgement.Built
            : related?.Invoke(made.Value, category.Value) == true ? Judgement.RelatedCategory : Judgement.NotBuilt;
    }

    /// <summary>
    /// What all the readings say of a word: built only when each of the new entry's categories is, and then
    /// <c>Reading</c> is one that builds it.
    /// </summary>
    public static (Judgement Says, int Reading) Decide(Guid newEntry, IReadOnlyList<Guid> components,
        IReadOnlyList<Guid?> categories, IReadOnlyList<IReadOnlyList<Morpheme>> readings,
        Func<Guid, Guid, bool>? related = null)
    {
        var doubts = new List<Judgement>();
        var building = -1;
        var all = true;
        foreach (var category in categories.DefaultIfEmpty(null))
        {
            var says = readings.Select(reading => Judge(newEntry, components, category, reading, related)).ToList();
            var at = says.IndexOf(Judgement.Built);
            if (at >= 0)
            {
                if (building < 0) building = at;
                continue;
            }
            all = false;
            doubts.AddRange(says);
        }
        return all ? (Judgement.Built, building)
            : doubts.Contains(Judgement.CategoryUnknown) ? (Judgement.CategoryUnknown, -1)
            : doubts.Contains(Judgement.RelatedCategory) ? (Judgement.RelatedCategory, -1)
            : (Judgement.NotBuilt, -1);
    }

    // With two derivational affixes, or stems of two categories, a flat list of morphemes does not say which wins.
    private static Guid? CategoryOf(IReadOnlyList<Morpheme> reading)
    {
        // A derivational affix with no To category keeps the category of what it attaches to.
        var derivations = reading.Where(morpheme => morpheme is { Role: Role.Derivational, Category: not null }).ToArray();
        if (derivations.Length > 0) return derivations.Length == 1 ? derivations[0].Category : null;
        var stems = reading.Where(morpheme => morpheme.Role == Role.Stem).Select(morpheme => morpheme.Category)
            .Distinct().ToArray();
        return stems.Length == 1 ? stems[0] : null;
    }

    /// <summary>Why a new complex form cannot be judged by parsing it, or null when it can.</summary>
    public static string? WhyNotJudged(string? defaultForm, bool abstractComponent) =>
        string.IsNullOrWhiteSpace(defaultForm) ? NoDefaultVernacularForm
        : defaultForm.Any(char.IsWhiteSpace) ? Phrase
        : abstractComponent ? AbstractComponent : null;

    /// <summary>Marks every parsable word past the first <paramref name="room"/> as over the check's word limit.</summary>
    public static IReadOnlyList<Added> Cap(IReadOnlyList<Added> words, int room)
    {
        var taken = 0;
        return words.Select(word => word.NotJudged is null && ++taken > room ? word with { NotJudged = OverLimit } : word)
            .ToArray();
    }

    /// <summary>Why the search of a word did not finish; a word that cannot be segmented is simply not built.</summary>
    public static string? Unfinished(IEnumerable<string?> unknown) =>
        unknown.FirstOrDefault(why => why is not (null or "not-segmentable"));

    /// <summary>The non-abstract complex forms <paramref name="proposal"/> creates, read from the copy it is applied to.</summary>
    public static IReadOnlyList<Added> Read(LcmCache cache, Contract.Model.Proposal proposal)
    {
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var found = new List<Added>();
        foreach (var operation in proposal.Operations)
        {
            if (operation.Kind != LexDbEntriesOperationKinds.Create || operation.EntityId is not { } id ||
                !entries.TryGetObject(id.ToGuid(), out var entry) || entry.LexemeFormOA is not { IsAbstract: false } lexeme)
                continue;
            var link = entry.EntryRefsOS.FirstOrDefault(item => item.RefType == LexEntryRefTags.krtComplexForm);
            if (link is null) continue;
            var components = link.ComponentLexemesRS
                .Select(item => item is ILexSense sense ? sense.Entry : item as ILexEntry).OfType<ILexEntry>().ToArray();
            if (components.Length == 0) continue;
            var form = lexeme.Form.VernacularDefaultWritingSystem.Text;
            var why = WhyNotJudged(form, components.Any(item => item.LexemeFormOA?.IsAbstract == true));
            found.Add(new Added(string.IsNullOrWhiteSpace(form) ? entry.HeadWord.Text : form, entry, components, why));
        }
        return found;
    }

    /// <summary>The same decision over the parsed readings of <paramref name="added"/>.</summary>
    public static (Judgement Says, int Reading) Decide(LcmCache cache, Added added, IReadOnlyList<ParseAnalysis> analyses)
    {
        var objects = cache.ServiceLocator.ObjectRepository;
        T? Find<T>(string? id) where T : class, ICmObject =>
            Guid.TryParse(id, out var guid) && objects.TryGetObject(guid, out var found) ? found as T : null;
        Morpheme Read(ParseMorph morph)
        {
            var msa = Find<IMoMorphSynAnalysis>(morph.Msa);
            var entry = Find<IMoForm>(morph.Form)?.Owner as ILexEntry ?? msa?.Owner as ILexEntry;
            var (role, category) = msa switch
            {
                IMoStemMsa stem => (Role.Stem, stem.PartOfSpeechRA?.Guid),
                IMoInflAffMsa => (Role.Inflectional, null),
                IMoDerivAffMsa derivation => (Role.Derivational, derivation.ToPartOfSpeechRA?.Guid),
                _ => (Role.Other, (Guid?)null),
            };
            return new Morpheme(entry?.Guid ?? Guid.Empty, role, category);
        }
        bool Within(Guid inner, Guid outer)
        {
            for (var at = objects.TryGetObject(inner, out var found) ? found as IPartOfSpeech : null; at is not null;
                 at = at.Owner as IPartOfSpeech)
                if (at.Guid == outer) return true;
            return false;
        }
        var categories = added.Entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>()
            .Select(msa => msa.PartOfSpeechRA?.Guid).Distinct().ToArray();
        return Decide(added.Entry.Guid, added.Components.Select(item => item.Guid).ToArray(), categories,
            analyses.Select(analysis => (IReadOnlyList<Morpheme>)analysis.Morphs.Select(Read).ToArray()).ToArray(),
            (first, second) => Within(first, second) || Within(second, first));
    }
}
