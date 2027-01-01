using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Phonology;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Affected;

/// <summary>The Baseline copy and the after-grammar an operation is marked against.</summary>
internal sealed class MarkContext(LcmCache before, LcmCache after)
{
    public LcmCache Before { get; } = before;

    public LcmCache After { get; } = after;

    /// <summary>Whether a natural class an operation only names stays in its query even when it did not change.</summary>
    public bool KeepNamedClasses { get; init; }

    /// <summary>Senses created within the enclosing Proposal/batch, for pre-apply safe-sense checks.</summary>
    public CreatedSenseMap CreatedSenses { get; init; } = CreatedSenseMap.Empty;

    /// <summary>Whether StratumNames can move; null means conservative.</summary>
    public bool? StrataCanMove { get; init; }

    public IEnumerable<LcmCache> Sides => [Before, After];
}

/// <summary>How the walk reached an object.</summary>
internal enum WalkMode
{
    /// <summary>The operation changes the object: follow everything that depends on it, and refuse a class not followed.</summary>
    Target,

    /// <summary>The operation only names the object: mark it alone, and ignore a class that is not a mark kind.</summary>
    Reference,

    /// <summary>The walk came from an object it follows; an unknown class is ignored.</summary>
    Referrer,
}

/// <summary>What the walk of one side found.</summary>
internal sealed class Collector
{
    private readonly Dictionary<(MarkKind Kind, Guid? Id), bool> _marks = [];

    public IReadOnlyDictionary<(MarkKind Kind, Guid? Id), bool> Marks => _marks;

    public List<string> Unmarkable { get; } = [];

    public List<string> Inert { get; } = [];

    /// <summary>The natural classes whose referrers were followed, as opposed to classes an operation only names.</summary>
    public HashSet<Guid> FollowedClasses { get; } = [];

    public HashSet<string> Words { get; } = new(StringComparer.Ordinal);

    /// <summary>True when the walk reached a Grammar Guide section's StText: its prose names no corpus word.</summary>
    public bool NonCorpusText { get; set; }

    /// <summary>How many objects of the operation this side's grammar holds.</summary>
    public int Resolved { get; set; }

    /// <summary>Adds a mark; it is firm unless every adder said the object may be skipped.</summary>
    public void Add(MarkKind kind, Guid? id, bool mayBeAbsent = false)
    {
        var key = (kind, id);
        _marks[key] = !mayBeAbsent || (_marks.TryGetValue(key, out var firm) && firm);
    }

    public void Remove(MarkKind kind, Guid id) => _marks.Remove((kind, id));
}

/// <summary>
/// Follows an object of one grammar to the marks it stands for. The follow rules are those of the touched-words walk
/// (a referenced inflection class and its subclasses are MPR features on the stem MSA, on allomorphs and on a
/// derivational MSA's from and to sides; a slot is an inflectional MSA's slot; a feature is a feature structure an MSA
/// owns; an allomorph belongs to its entry), as FieldWorks' HCLoader reads them (ADR 0037). The marks name entries,
/// MSAs and rules by GUID and never an allomorph, because the screen keys an allomorph on its compile order.
/// </summary>
internal static class ObjectMarks
{
    public static void Walk(LcmCache cache, ICmObject obj, Collector found, WalkMode mode, HashSet<Guid>? seen = null)
    {
        seen ??= [];
        if (!seen.Add(obj.Guid)) return;
        var shallow = mode == WalkMode.Reference;
        switch (obj)
        {
            case ILexEntry entry:
                Entry(entry, found, new HashSet<Guid>());
                return;
            case ILexEntryRef reference:
                EntryRef(reference, found);
                return;
            case ILexSense sense:
                if (sense.MorphoSyntaxAnalysisRA is { } senseMsa) Msa(senseMsa, found);
                else found.Inert.Add("a sense with no grammatical info is read by no parse");
                return;
            case IMoForm form:
                if (form.Owner is ILexEntry owner) Entry(owner, found, new HashSet<Guid>());
                else Climb(cache, obj, found, mode, seen);
                return;
            case IMoMorphSynAnalysis msa:
                Msa(msa, found);
                return;
            case ILexEntryInflType inflType:
                found.Add(MarkKind.Affix, inflType.Guid);
                foreach (var slot in inflType.SlotsRC) Slot(slot, found, shallow: true);
                return;
            case IMoMorphAdhocProhib morphProhibition:
                if (morphProhibition.FirstMorphemeRA is { } first) Msa(first, found);
                foreach (var morph in morphProhibition.RestOfMorphsRS) Msa(morph, found);
                return;
            case IMoAlloAdhocProhib alloProhibition:
                if (alloProhibition.FirstAllomorphRA is { } firstAllo) Walk(cache, firstAllo, found, WalkMode.Referrer, seen);
                foreach (var allo in alloProhibition.RestOfAllosRS) Walk(cache, allo, found, WalkMode.Referrer, seen);
                return;
            case IMoCompoundRule compound:
                found.Add(MarkKind.CompoundRule, compound.Guid);
                return;
            case IMoInflClass inflClass:
                if (!shallow) InflClass(cache, inflClass, found);
                return;
            case IMoInflAffixSlot slot:
                Slot(slot, found, shallow);
                return;
            case IMoInflAffixTemplate template:
                Template(template, found, shallow);
                return;
            case IMoStemName stemName:
                if (!shallow) StemName(stemName, found);
                return;
            case IPartOfSpeech pos:
                if (!shallow) PartOfSpeech(pos, found);
                return;
            case IPhEnvironment environment:
                Environment(environment, found, shallow, followOwners: false);
                return;
            case IPhNaturalClass naturalClass:
                NaturalClass(cache, naturalClass, found, shallow);
                return;
            case IPhPhonContext context:
                Context(context, found, shallow, seen);
                return;
            case IPhSegmentRule rule:
                found.Add(MarkKind.PhonRule, rule.Guid);
                return;
            case IFsFeatDefn or IFsSymFeatVal:
                Feature(cache, obj, found, shallow);
                return;
            case IFsFeatStrucType featType:
                FeatureType(cache, featType, found, shallow);
                return;
            case IPhPhoneme or IPhTerminalUnit or IPhPhonemeSet:
                if (mode == WalkMode.Target) found.Unmarkable.Add("alphabet: a change to the sound inventory changes how every word segments");
                return;
            case IMoStratum:
                if (mode == WalkMode.Target) found.Unmarkable.Add("stratum: a stratum's order and rules bound no referrer");
                return;
            case ICmPossibility possibility:
                Possibility(cache, possibility, found, mode);
                return;
            case IWfiWordform wordform:
                Words(cache, wordform, found);
                return;
            case IWfiAnalysis or IWfiMorphBundle:
                Climb(cache, obj, found, mode, seen);
                return;
            case IStText text:
                Words(cache, text, found);
                return;
            case SIL.LCModel.IText document:
                if (document.ContentsOA is { } contents) Words(cache, contents, found);
                return;
            case IStTxtPara or ISegment:
                Climb(cache, obj, found, mode, seen);
                return;
            case IMoMorphData:
                if (mode == WalkMode.Target) found.Unmarkable.Add("MoMorphData: a grammar-wide setting no referrer bounds");
                return;
            case IPhPhonData or ILexDb or IFsFeatureSystem or ICmPossibilityList:
                if (mode == WalkMode.Target) found.Unmarkable.Add(obj.ClassName + ": a container whose change names no object");
                return;
            case ILangProject:
                if (mode == WalkMode.Target) found.Unmarkable.Add("alphabet: a project-wide writing system change changes how every word segments");
                return;
            default:
                Climb(cache, obj, found, mode, seen);
                return;
        }
    }

    /// <summary>
    /// The allomorph an environment-list edit names, when the environment it adds or removes can stand for it; else null
    /// and the owning entry is marked. The guarantee is PanGloss's joint check of every changed environment of a morpheme
    /// (free fluctuation between allomorphs can change with no witness of any one environment), which holds only while all
    /// of them share one query; <see cref="AffectedMarks"/> merges every environment-only mark of a Proposal into one. The
    /// entry stays marked when the allomorph is new or gone on one side, was or becomes unconditioned (it then applies
    /// everywhere), is an infix (positions are wide), or names an environment neither grammar holds. A variant entry also
    /// keeps the mark, as belt and braces: PanGloss's environment kind already follows variant copies.
    /// </summary>
    public static Guid? EnvironmentListEdit(OperationEnvelope operation, LcmCache[] sides)
    {
        if (operation.Kind is not ("grammar/moAffixAllomorph/addRefPhoneEnv" or "grammar/moAffixAllomorph/removeRefPhoneEnv"
            or "grammar/moStemAllomorph/addRefPhoneEnv" or "grammar/moStemAllomorph/removeRefPhoneEnv")) return null;
        if (operation.Target?.ToGuid() is not { } formId) return null;
        if (operation.After is not { ValueKind: JsonValueKind.Object } payload || !payload.TryGetProperty("member", out var member) ||
            member.ValueKind != JsonValueKind.String || !CanonicalId.TryParse(member.GetString(), out var memberId)) return null;
        if (!sides.Any(cache => cache.ServiceLocator.ObjectRepository.TryGetObject(memberId.ToGuid(), out _))) return null;
        foreach (var cache in sides)
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(formId, out var form)) return null;
            if (form.Owner is not ILexEntry entry) return null;
            var environments = form switch
            {
                IMoStemAllomorph stem => stem.PhoneEnvRC.Count,
                IMoAffixAllomorph { PositionRS.Count: 0 } affix => affix.PhoneEnvRC.Count,
                _ => 0,
            };
            if (environments == 0) return null;
            if (entry.EntryRefsOS.Any(reference => reference.RefType == LexEntryRefTags.krtVariant)) return null;
            if (cache.ServiceLocator.GetInstance<ILexEntryRefRepository>().AllInstances().Any(reference =>
                reference.RefType == LexEntryRefTags.krtVariant && reference.ComponentLexemesRS.Any(component =>
                    component == entry || (component as ILexSense)?.Entry == entry))) return null;
        }
        return formId;
    }

    /// <summary>
    /// Whether <paramref name="target"/> is a form the Proposal creates on an entry it creates, and that entry's marks
    /// name a root or an affix. The Baseline has no reading with that form, and an environment on it restricts only that
    /// form, so every reading the link can change contains the new entry and those marks reach the word. A moved form, or
    /// one on an existing entry, does not count. Kept on the whole environment mark, as not proven by a test: a clitic, a
    /// variant entry of an affix and a variant of an inflectional type.
    /// </summary>
    public static bool IsPartOfNewEntry(Guid? target, LcmCache before, LcmCache after)
    {
        var baseline = before.ServiceLocator.ObjectRepository;
        if (target is not { } id || baseline.TryGetObject(id, out _) ||
            !after.ServiceLocator.ObjectRepository.TryGetObject(id, out var obj)) return false;
        if (obj is not IMoForm || obj.Owner is not ILexEntry entry || baseline.TryGetObject(entry.Guid, out _))
            return false;
        if (entry.AlternateFormsOS.Append(entry.LexemeFormOA).Any(form => form?.MorphTypeRA?.Guid is { } type &&
            (type == MoMorphTypeTags.kguidMorphClitic || type == MoMorphTypeTags.kguidMorphProclitic ||
                type == MoMorphTypeTags.kguidMorphEnclitic))) return false;
        var covered = new Collector();
        Walk(after, obj, covered, WalkMode.Target);
        var variants = entry.EntryRefsOS.Where(reference => reference.RefType == LexEntryRefTags.krtVariant).ToArray();
        if (variants.Any(reference => reference.VariantEntryTypesRS.Any(type => type is ILexEntryInflType))) return false;
        if (variants.Length > 0 && covered.Marks.Keys.Any(key => key.Kind != MarkKind.Root)) return false;
        return covered.Unmarkable.Count == 0 && covered.Marks.Keys.Any(key => key.Kind is MarkKind.Root or MarkKind.Affix);
    }

    /// <summary>
    /// The templates using a slot that <paramref name="ids"/> reach and that starts or stops loading. HCLoader loads only
    /// the slots that have a loaded affix, so the first affix of an obligatory slot takes readings from words that hold
    /// no affix of it, and removing the last one gives them back. The first or last affix of an optional slot does the
    /// same to a non-final template that holds no other loaded slot.
    /// </summary>
    public static IReadOnlyList<Guid> TemplatesOfSlotsStartingOrStoppingToLoad(IEnumerable<Guid> ids, LcmCache before, LcmCache after)
    {
        LcmCache[] sides = [before, after];
        var slots = new HashSet<Guid>();
        foreach (var cache in sides)
            foreach (var id in ids)
                if (cache.ServiceLocator.ObjectRepository.TryGetObject(id, out var obj))
                    slots.UnionWith(SlotsReached(obj).Select(slot => slot.Guid));
        var templates = new HashSet<Guid>();
        foreach (var id in slots)
        {
            var found = sides.Select(cache =>
                cache.ServiceLocator.ObjectRepository.TryGetObject(id, out var obj) ? obj as IMoInflAffixSlot : null).ToArray();
            var loaded = found.Select(slot => slot is not null && HasLoadedAffix(slot)).ToArray();
            if (loaded[0] == loaded[1]) continue;
            var filledSide = loaded[0] ? 0 : 1;
            var emptySide = 1 - filledSide;
            var optional = found[filledSide]!.Optional;
            foreach (var template in found.OfType<IMoInflAffixSlot>()
                .SelectMany(slot => slot.ReferringObjects.OfType<IMoInflAffixTemplate>()))
            {
                if (!optional || TemplateStartsOrStopsLoading(template.Guid, id, sides[emptySide], sides[filledSide]))
                    templates.Add(template.Guid);
            }
        }
        return [.. templates];
    }

    private static bool TemplateStartsOrStopsLoading(Guid templateId, Guid slotId, LcmCache emptySide, LcmCache filledSide)
    {
        var onFilled = filledSide.ServiceLocator.ObjectRepository.TryGetObject(templateId, out var filledObj)
            ? filledObj as IMoInflAffixTemplate : null;
        if (onFilled is not { Disabled: false }) return false;
        var onEmpty = emptySide.ServiceLocator.ObjectRepository.TryGetObject(templateId, out var emptyObj)
            ? emptyObj as IMoInflAffixTemplate : null;
        if (onEmpty is { Disabled: true }) return false;
        if (onEmpty is not null && onEmpty.PrefixSlotsRS.Concat(onEmpty.SuffixSlotsRS)
                .Any(other => other.Guid != slotId && HasLoadedAffix(other)))
            return false;
        // A final template only flips the bare stem when a sibling non-final template is active on the POS.
        return !onFilled.Final || HasActiveNonFinalSibling(onFilled) ||
            (onEmpty is not null && HasActiveNonFinalSibling(onEmpty));
    }

    private static bool HasActiveNonFinalSibling(IMoInflAffixTemplate template) =>
        template.Owner is IPartOfSpeech pos && pos.AffixTemplatesOS.Any(other =>
            other.Guid != template.Guid && other is { Final: false, Disabled: false } && IsActiveTemplate(other));

    // The slots whose loaded affixes an edit of this object can change.
    private static IEnumerable<IMoInflAffixSlot> SlotsReached(ICmObject obj) => obj switch
    {
        IMoInflAffixSlot slot => [slot],
        IMoInflAffMsa msa => msa.SlotsRC,
        ILexEntry entry => entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>().SelectMany(msa => msa.SlotsRC),
        ILexSense { MorphoSyntaxAnalysisRA: IMoInflAffMsa msa } => msa.SlotsRC,
        IMoForm { Owner: ILexEntry entry } => SlotsReached(entry),
        _ => [],
    };

    // As PanGloss is_valid_rule_form / HCLoader.IsValidRuleForm: a parsed entry with a usable rule form.
    private static bool HasLoadedAffix(IMoInflAffixSlot slot) => slot.ReferringObjects.OfType<IMoInflAffMsa>().Any(msa =>
        msa.Owner is ILexEntry { DoNotUseForParsing: false } entry && HasLoadableAffixEntry(entry));

    private static bool HasLoadableAffixEntry(ILexEntry entry)
    {
        var forms = entry.AlternateFormsOS.Append(entry.LexemeFormOA).ToArray();
        if (forms.Any(form => form is IMoAffixProcess process && (process.InputOS.Count > 1 || process.OutputOS.Count > 1)))
            return true;
        if (forms.Any(form => form?.MorphTypeRA?.Guid == MoMorphTypeTags.kguidMorphCircumfix))
        {
            return forms.Any(form => IsPrefixHalf(form) && IsLoadableAffixForm(form)) &&
                forms.Any(form => IsSuffixHalf(form) && IsLoadableAffixForm(form));
        }
        return forms.Any(IsLoadableAffixForm);
    }

    private static bool IsPrefixHalf(IMoForm? form) => form?.MorphTypeRA?.Guid is { } type &&
        (type == MoMorphTypeTags.kguidMorphPrefix || type == MoMorphTypeTags.kguidMorphPrefixingInterfix);

    private static bool IsSuffixHalf(IMoForm? form) => form?.MorphTypeRA?.Guid is { } type &&
        (type == MoMorphTypeTags.kguidMorphSuffix || type == MoMorphTypeTags.kguidMorphSuffixingInterfix);

    private static bool IsLoadableAffixForm(IMoForm? form)
    {
        if (form is IMoAffixProcess process) return process.InputOS.Count > 1 || process.OutputOS.Count > 1;
        if (form is not { IsAbstract: false, MorphTypeRA: { } type }) return false;
        var guid = type.Guid;
        var isInfix = guid == MoMorphTypeTags.kguidMorphInfix || guid == MoMorphTypeTags.kguidMorphInfixingInterfix;
        if (!isInfix &&
            guid != MoMorphTypeTags.kguidMorphPrefix && guid != MoMorphTypeTags.kguidMorphPrefixingInterfix &&
            guid != MoMorphTypeTags.kguidMorphSuffix && guid != MoMorphTypeTags.kguidMorphSuffixingInterfix &&
            guid != MoMorphTypeTags.kguidMorphProclitic && guid != MoMorphTypeTags.kguidMorphEnclitic)
            return false;
        var text = form.Form.VernacularDefaultWritingSystem?.Text?.Replace("\u25CC", string.Empty);
        if (string.IsNullOrWhiteSpace(text)) return false;
        // A bracket reduplication pattern other than standalone stem-copy `[...]` needs a valid environment.
        if (text.Replace("[...]", string.Empty, StringComparison.Ordinal).Contains('['))
            if (form is not IMoAffixAllomorph { PhoneEnvRC.Count: > 0 } affix ||
                !affix.PhoneEnvRC.Any(env => IsValidEnvironment(affix.Cache, env)))
                return false;
        if (isInfix)
            return form is IMoAffixAllomorph { PositionRS.Count: > 0 } infix &&
                infix.PositionRS.Any(env => IsValidEnvironment(infix.Cache, env));
        return true;
    }

    private static bool IsValidEnvironment(LcmCache cache, IPhEnvironment environment)
    {
        var pattern = environment.StringRepresentation?.Text;
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        var phonology = cache.LangProject.PhonologicalDataOA;
        if (phonology is null) return true;
        var recognizer = new PhonEnvRecognizer(
            phonology.AllPhonemes().Select(phoneme => phoneme.Replace("\u25CC", string.Empty)).ToArray(),
            phonology.AllNaturalClassAbbrs().ToArray());
        return recognizer.Recognize(pattern);
    }

    // An object with no rule of its own stands for its owner.
    private static void Climb(LcmCache cache, ICmObject obj, Collector found, WalkMode mode, HashSet<Guid> seen)
    {
        if (obj.Owner is { } owner && owner is not ILangProject) Walk(cache, owner, found, mode, seen);
        else if (mode == WalkMode.Target) found.Unmarkable.Add(obj.ClassName + ": not followed to a parse");
    }

    // A whole entry, and the main entries of a variant.
    private static void Entry(ILexEntry entry, Collector found, HashSet<Guid> seen)
    {
        if (!seen.Add(entry.Guid)) return;
        var skipped = entry.DoNotUseForParsing;
        foreach (var msa in entry.MorphoSyntaxAnalysesOC) Msa(msa, found, skipped);
        foreach (var reference in entry.EntryRefsOS.Where(reference => reference.RefType == LexEntryRefTags.krtVariant))
            foreach (var component in reference.ComponentLexemesRS)
                if ((component as ILexEntry ?? (component as ILexSense)?.Entry) is { } main) Entry(main, found, seen);
    }

    private static void EntryRef(ILexEntryRef reference, Collector found)
    {
        if (reference.RefType != LexEntryRefTags.krtVariant)
        {
            found.Inert.Add("a complex form link is read by no parse");
            return;
        }
        if (reference.Owner is ILexEntry owner) Entry(owner, found, []);
        foreach (var component in reference.ComponentLexemesRS)
            if ((component as ILexEntry ?? (component as ILexSense)?.Entry) is { } main) Entry(main, found, []);
    }

    private static void Msa(IMoMorphSynAnalysis msa, Collector found, bool? skipped = null)
    {
        var owner = msa.Owner as ILexEntry;
        var absent = skipped ?? owner?.DoNotUseForParsing ?? false;
        switch (msa)
        {
            case IMoStemMsa when owner is not null:
                found.Add(MarkKind.Root, owner.Guid, absent);
                return;
            case IMoInflAffMsa or IMoDerivAffMsa or IMoUnclassifiedAffixMsa:
                // PanGloss skips an affix entry whose only forms are unpositioned infixes.
                found.Add(MarkKind.Affix, msa.Guid, absent || IsUnpositionedInfixEntry(owner));
                return;
            case IMoStemMsa:
                // A stem analysis a compound rule owns is covered by the rule.
                if (msa.Owner is IMoCompoundRule compound) found.Add(MarkKind.CompoundRule, compound.Guid);
                else found.Unmarkable.Add("MoStemMsa: owned by neither an entry nor a compound rule");
                return;
            default:
                found.Unmarkable.Add(msa.ClassName + ": not followed to a parse");
                return;
        }
    }

    // PanGloss resolves category marks to the POS subtree, analyses, templates, phon subrules and affix allomorphs.
    private static void PartOfSpeech(IPartOfSpeech pos, Collector found)
    {
        bool Read(IPartOfSpeech node) =>
            node.ReferringObjects.OfType<IMoMorphSynAnalysis>().Any() ||
            node.ReferringObjects.OfType<IPhSegRuleRHS>().Any() ||
            node.ReferringObjects.OfType<IMoAffixAllomorph>().Any() ||
            node.AffixTemplatesOS.Any(IsActiveTemplate) ||
            node.SubPossibilitiesOS.OfType<IPartOfSpeech>().Any(Read);
        if (Read(pos))
            found.Add(MarkKind.Category, pos.Guid);
        else found.Inert.Add("a part of speech no grammatical info, affix allomorph, phonological rule or active affix template uses is read by no parse");
    }

    // A stem name is read by the stem allomorphs that carry it and the derivational affixes that require it.
    private static void StemName(IMoStemName stemName, Collector found)
    {
        var before = found.Marks.Count;
        foreach (var referrer in stemName.ReferringObjects)
        {
            if (referrer is IMoStemAllomorph { Owner: ILexEntry entry }) Entry(entry, found, []);
            else if (referrer is IMoDerivAffMsa affix) Msa(affix, found);
            else found.Unmarkable.Add(referrer.ClassName + ": a stem name referrer that is not followed to a parse");
        }
        if (found.Marks.Count == before && found.Unmarkable.Count == 0)
            found.Inert.Add("a stem name nothing refers to is read by no parse");
    }

    // A referenced class stands for its subclasses too (HCLoader.LoadAllInflClasses), so ancestors count.
    private static void InflClass(LcmCache cache, IMoInflClass edited, Collector found)
    {
        var classes = new HashSet<IMoInflClass>();
        void Down(IMoInflClass inflClass)
        {
            if (!classes.Add(inflClass)) return;
            foreach (var subclass in inflClass.SubclassesOC) Down(subclass);
        }
        Down(edited);
        for (var parent = edited.Owner as IMoInflClass; parent is not null; parent = parent.Owner as IMoInflClass) classes.Add(parent);
        var before = found.Marks.Count;
        foreach (var inflClass in classes)
            foreach (var referrer in inflClass.ReferringObjects)
            {
                if (referrer is IMoMorphSynAnalysis analysis) Msa(analysis, found);
                else if (referrer is IMoForm { Owner: ILexEntry owner }) Entry(owner, found, []);
            }
        foreach (var stem in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances().Where(stem => stem.InflectionClassRA is null))
        {
            var pos = stem.PartOfSpeechRA;
            while (pos is not null && pos.DefaultInflectionClassRA is null) pos = pos.Owner as IPartOfSpeech;
            if (pos?.DefaultInflectionClassRA is { } fallback && classes.Contains(fallback)) Msa(stem, found);
        }
        if (found.Marks.Count == before) found.Inert.Add("an inflection class nothing refers to is read by no parse");
        else
            // A class is an MPR bit: itself, its subclasses and its ancestors are the feature ids a stem or an affix tests.
            foreach (var inflClass in classes) found.Add(MarkKind.Feature, inflClass.Guid, mayBeAbsent: true);
    }

    internal static bool HasAnyMsa(IMoInflAffixSlot slot) =>
        slot.ReferringObjects.OfType<IMoInflAffMsa>().Any();

    internal static bool IsActiveTemplate(IMoInflAffixTemplate template) =>
        !template.Disabled && template.PrefixSlotsRS.Concat(template.SuffixSlotsRS).Any(HasAnyMsa);

    // Only an active template reads a populated slot; unused or disabled slots are skipped by HCLoader.
    private static void Slot(IMoInflAffixSlot slot, Collector found, bool shallow)
    {
        if (shallow) return;
        var activeTemplates = slot.ReferringObjects.OfType<IMoInflAffixTemplate>().Where(IsActiveTemplate).ToArray();
        var hasRules = HasAnyMsa(slot) || slot.ReferringObjects.OfType<ILexEntryInflType>().Any();
        if (!hasRules || activeTemplates.Length == 0)
        {
            found.Inert.Add("an affix slot with no affix or no active template is read by no parse");
            return;
        }
        if (HasAnyMsa(slot))
            // PanGloss omits slots whose MSAs all fail to build rules, so allow absent.
            found.Add(MarkKind.Slot, slot.Guid, mayBeAbsent: true);
        else
            // PanGloss omits ILexEntryInflType-only slots without an MSA; mark active templates.
            foreach (var template in activeTemplates) Template(template, found, shallow);
    }

    private static void Template(IMoInflAffixTemplate template, Collector found, bool shallow)
    {
        if (shallow) return;
        if (IsActiveTemplate(template))
            // PanGloss omits templates whose slots all lack compiled rules, so allow absent.
            found.Add(MarkKind.Template, template.Guid, mayBeAbsent: true);
        else
            found.Inert.Add("a disabled or empty affix template is read by no parse");
    }

    private static bool IsUnpositionedInfixEntry(ILexEntry? entry)
    {
        if (entry is null) return false;
        var forms = entry.AlternateFormsOS.Append(entry.LexemeFormOA).ToArray();
        return !forms.Any(IsLoadableAffixForm) && forms.Any(form =>
            form?.MorphTypeRA?.Guid is { } type &&
            (type == MoMorphTypeTags.kguidMorphInfix || type == MoMorphTypeTags.kguidMorphInfixingInterfix));
    }

    // An unreferenced environment is dropped from the grammar; a class keeps the owners marked.
    private static void Environment(IPhEnvironment environment, Collector found, bool shallow, bool followOwners)
    {
        if (!shallow && !environment.ReferringObjects.Any())
        {
            found.Inert.Add("an environment nothing refers to is read by no parse");
            return;
        }
        found.Add(MarkKind.Environment, environment.Guid);
        if (!followOwners) return;
        foreach (var form in environment.ReferringObjects.OfType<IMoForm>())
            if (form.Owner is ILexEntry owner) Entry(owner, found, []);
    }

    // A pooled context has no identity in the compiled grammar; its environments and rules carry it.
    private static void Context(IPhPhonContext context, Collector found, bool shallow, HashSet<Guid> seen)
    {
        if (shallow) return;
        if (context.Owner is not IPhPhonData)
        {
            Climb(context.Cache, context, found, WalkMode.Target, seen);
            return;
        }
        var before = found.Marks.Count + found.Unmarkable.Count;
        foreach (var referrer in context.ReferringObjects)
        {
            if (referrer is IPhEnvironment environment) Environment(environment, found, shallow: false, followOwners: true);
            else if (referrer is IPhPhonContext outer) { if (seen.Add(outer.Guid)) Context(outer, found, shallow: false, seen); }
            else if (referrer.OwnerOfClass<IPhSegmentRule>() is { } rule) found.Add(MarkKind.PhonRule, rule.Guid);
            else if (referrer.OwnerOfClass<IPhEnvironment>() is { } owningEnvironment) Environment(owningEnvironment, found, shallow: false, followOwners: true);
            else found.Unmarkable.Add(referrer.ClassName + ": a context referrer that is not followed to a parse");
        }
        if (found.Marks.Count + found.Unmarkable.Count == before) found.Inert.Add("a context no environment or rule refers to is read by no parse");
    }

    /// <summary>
    /// Takes out each natural class an operation only names and both grammars hold alike, where an environment or
    /// phonological rule that names it is marked too: that mark reaches the changed words, the class every user of it.
    /// </summary>
    public static void DropUnchangedNamedClasses((LcmCache Cache, Collector Found)[] sides)
    {
        var marks = sides.SelectMany(side => side.Found.Marks.Keys).ToHashSet();
        foreach (var (kind, id) in marks)
            if (kind == MarkKind.NaturalClass && id is { } classId && !sides.Any(side => side.Found.FollowedClasses.Contains(classId)) &&
                sides.Any(side => NamedByAMarked(side.Cache, classId, marks)) &&
                ReadClass(sides[0].Cache, classId) is { } before && before == ReadClass(sides[1].Cache, classId))
                foreach (var side in sides) side.Found.Remove(kind, classId);
    }

    private static bool NamedByAMarked(LcmCache cache, Guid classId, IEnumerable<(MarkKind Kind, Guid? Id)> marks)
    {
        var objects = cache.ServiceLocator.ObjectRepository;
        if (!objects.TryGetObject(classId, out var obj) || obj is not IPhNaturalClass naturalClass) return false;
        var labels = UnusedObjects.Labels(naturalClass).ToHashSet(StringComparer.Ordinal);
        var rules = naturalClass.ReferringObjects
            .Select(referrer => (referrer as ICmObject)?.OwnerOfClass<IPhSegmentRule>()?.Guid).OfType<Guid>().ToHashSet();
        return marks.Any(mark => mark.Id is { } id && (mark.Kind == MarkKind.PhonRule ? rules.Contains(id)
            : mark.Kind == MarkKind.Environment && objects.TryGetObject(id, out var marked) &&
                marked is IPhEnvironment environment &&
                UnusedObjects.BracketedNames(environment.StringRepresentation?.Text).Any(labels.Contains)));
    }

    // What environment strings and rules read of a class; null when it is absent or of a shape not compared.
    private static string? ReadClass(LcmCache cache, Guid id)
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id, out var obj) || obj is not IPhNaturalClass naturalClass) return null;
        IEnumerable<string>? members = naturalClass switch
        {
            IPhNCSegments segments => segments.SegmentsRC.Select(segment => segment.Guid.ToString("D")),
            IPhNCFeatures { FeaturesOA: { } features } when features.FeatureSpecsOC.All(spec => spec is IFsClosedValue) =>
                features.FeatureSpecsOC.Cast<IFsClosedValue>().Select(value => $"{value.FeatureRA?.Guid}={value.ValueRA?.Guid}"),
            _ => null,
        };
        return members is null ? null : string.Join('\n', UnusedObjects.Labels(naturalClass).Order(StringComparer.Ordinal)
            .Append(naturalClass.ClassName).Concat(members.Order(StringComparer.Ordinal)));
    }

    private static bool NamedByAnEnvironment(LcmCache cache, IPhNaturalClass naturalClass)
    {
        var labels = UnusedObjects.Labels(naturalClass).ToHashSet(StringComparer.Ordinal);
        return cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Any(environment =>
            UnusedObjects.BracketedNames(environment.StringRepresentation?.Text).Any(labels.Contains));
    }

    private static void NaturalClass(LcmCache cache, IPhNaturalClass naturalClass, Collector found, bool shallow)
    {
        if (!shallow && !naturalClass.ReferringObjects.Any() && !NamedByAnEnvironment(cache, naturalClass))
        {
            found.Inert.Add("a natural class nothing refers to is read by no parse");
            return;
        }
        found.Add(MarkKind.NaturalClass, naturalClass.Guid);
        if (shallow) return;
        found.FollowedClasses.Add(naturalClass.Guid);
        foreach (var referrer in naturalClass.ReferringObjects)
        {
            var followed = false;
            for (var step = referrer as ICmObject; step is not null && !followed; step = step.Owner)
            {
                switch (step)
                {
                    case IPhSegmentRule rule: found.Add(MarkKind.PhonRule, rule.Guid); followed = true; break;
                    case IPhEnvironment environment: Environment(environment, found, shallow: false, followOwners: true); followed = true; break;
                    case IPhPhonContext { Owner: IPhPhonData } pooled: Context(pooled, found, shallow: false, [pooled.Guid]); followed = true; break;
                    case IMoForm { Owner: ILexEntry owner }: Entry(owner, found, []); followed = true; break;
                }
            }
            if (!followed) found.Unmarkable.Add(referrer.ClassName + ": a natural class referrer that is not followed to a parse");
        }
    }

    // A referenced feature is bounded by its owning structure; only direct feature edits mark it globally.
    private static void Feature(LcmCache cache, ICmObject feature, Collector found, bool shallow)
    {
        if (shallow) return;
        var before = found.Marks.Count;
        FollowFeatureReferrers(cache, feature, found, "feature");
        if (found.Marks.Count == before && found.Unmarkable.Count == 0) found.Inert.Add("a feature nothing refers to is read by no parse");
        else found.Add(MarkKind.Feature, feature.Guid);
    }

    private static void FeatureType(LcmCache cache, IFsFeatStrucType featType, Collector found, bool shallow)
    {
        if (shallow) return;
        var before = found.Marks.Count;
        FollowFeatureReferrers(cache, featType, found, "feature type");
        if (found.Marks.Count == before && found.Unmarkable.Count == 0)
            found.Inert.Add("nothing in the grammar refers to this feature type yet");
    }

    private static void FollowFeatureReferrers(LcmCache cache, ICmObject feature, Collector found, string label)
    {
        foreach (var referrer in feature.ReferringObjects)
        {
            if (referrer.OwnerOfClass<IMoMorphSynAnalysis>() is { } owner) Msa(owner, found);
            else if (referrer.OwnerOfClass<IMoForm>() is { Owner: ILexEntry entry }) Entry(entry, found, []);
            else if (referrer.OwnerOfClass<IPhSegmentRule>() is { } rule) found.Add(MarkKind.PhonRule, rule.Guid);
            else if (referrer.OwnerOfClass<IPhNaturalClass>() is { } naturalClass) NaturalClass(cache, naturalClass, found, shallow: false);
            else if (referrer.OwnerOfClass<IMoStemName>() is { } stemName) StemName(stemName, found);
            else if (referrer.OwnerOfClass<ILexEntryInflType>() is { } inflType) found.Add(MarkKind.Affix, inflType.Guid);
            else found.Unmarkable.Add($"{referrer.ClassName}: a {label} referrer that is not followed to a parse");
        }
    }

    internal static bool IsExceptionFeature(LcmCache cache, ICmPossibility possibility) =>
        cache.LangProject.MorphologicalDataOA?.ProdRestrictOA is { } list && possibility.OwnerOfClass<ICmPossibilityList>()?.Guid == list.Guid;

    // An exception feature reaches its holders and testers, and its own id is marked too.
    private static void Possibility(LcmCache cache, ICmPossibility possibility, Collector found, WalkMode mode)
    {
        if (IsGuideItem(cache, possibility))
        {
            if (mode == WalkMode.Target)
            {
                found.NonCorpusText = true;
                found.Inert.Add("a Grammar Guide section's prose is read by no parse");
            }
            return;
        }
        var exception = IsExceptionFeature(cache, possibility);
        if (mode == WalkMode.Reference)
        {
            if (exception) found.Add(MarkKind.Feature, possibility.Guid, mayBeAbsent: true);
            return;
        }
        var before = found.Marks.Count;
        foreach (var referrer in possibility.ReferringObjects)
        {
            if (referrer is IMoMorphSynAnalysis analysis) Msa(analysis, found);
            else if (referrer is IMoForm { Owner: ILexEntry entry }) Entry(entry, found, []);
            else if (referrer.OwnerOfClass<IPhSegmentRule>() is { } rule) found.Add(MarkKind.PhonRule, rule.Guid);
            else if (referrer is IMoCompoundRule compound) found.Add(MarkKind.CompoundRule, compound.Guid);
            else if (referrer.OwnerOfClass<IMoCompoundRule>() is { } owningCompound) found.Add(MarkKind.CompoundRule, owningCompound.Guid);
            else if (referrer is IPhPhonRuleFeat || referrer.OwnerOfClass<IPhPhonRuleFeat>() is not null || exception)
                found.Unmarkable.Add(referrer.ClassName + ": a rule feature referrer that is not followed to a parse");
        }
        if (found.Marks.Count == before && found.Unmarkable.Count == 0) found.Inert.Add("a list item no analysis or rule refers to is read by no parse");
        else if (exception) found.Add(MarkKind.Feature, possibility.Guid, mayBeAbsent: true);
    }

    private static void Words(LcmCache cache, IWfiWordform wordform, Collector found)
    {
        var text = wordform.Form.get_String(cache.DefaultVernWs)?.Text;
        if (string.IsNullOrEmpty(text))
            for (var index = 0; index < wordform.Form.StringCount && string.IsNullOrEmpty(text); index++)
                text = wordform.Form.GetStringFromIndex(index, out _)?.Text;
        if (!string.IsNullOrEmpty(text)) found.Words.Add(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(text));
    }

    // A Guide item (section, pattern or pattern form) lives in a Guide list and is read by no parse.
    private static bool IsGuideItem(LcmCache cache, ICmPossibility item) =>
        GdrSectionSupport.ListHolding(item) is { } list &&
        GdrSectionSupport.AllGuideLists(cache).Contains(list);

    // A Guide section's body is the Discussion of an item in a Guide list.
    private static bool IsGuideText(IStText text) =>
        text.Owner is ICmPossibility item && IsGuideItem(text.Cache, item);

    private static void Words(LcmCache cache, IStText text, Collector found)
    {
        // Guide prose and fences name no corpus word (#1757); any other StText, Scripture too, keeps its words.
        if (IsGuideText(text))
        {
            found.NonCorpusText = true;
            found.Inert.Add("a Grammar Guide section's prose is read by no parse");
            return;
        }
        found.Words.UnionWith(WordsOf(cache, text.ParagraphsOS.OfType<IStTxtPara>()));
    }

    /// <summary>The words of the paragraphs an append names, as they stand in <paramref name="cache"/>.</summary>
    public static IReadOnlyList<string> AppendedWords(LcmCache cache, TextAppendPayload payload)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var paragraphs = payload.Paragraphs.Select(paragraph =>
            repository.TryGetObject(paragraph.Id.ToGuid(), out var found) ? found as IStTxtPara : null);
        return [.. WordsOf(cache, paragraphs.OfType<IStTxtPara>())];
    }

    // The same word breaker the corpus universe uses: the writing system's word-forming characters.
    private static IEnumerable<string> WordsOf(LcmCache cache, IEnumerable<IStTxtPara> paragraphs)
    {
        var tokeniser = new WritingSystemWordTokeniser(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem);
        return paragraphs.SelectMany(paragraph => tokeniser.Tokenise(paragraph.Contents?.Text ?? ""))
            .Select(SIL.Motif.Contract.Dispositions.WordTypeKey.Of);
    }
}
