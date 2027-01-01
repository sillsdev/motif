using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Affected;

/// <summary>How the marks treat the operations of one kind.</summary>
public enum MarkFamily
{
    /// <summary>Follow the objects the operation names to marks.</summary>
    Follow,

    /// <summary>No parse reads what the operation edits.</summary>
    Inert,

    /// <summary>The operation changes something no mark can bound.</summary>
    Unmarkable,

    /// <summary>The operation names words that join the set without a screen.</summary>
    DirectWords,

    /// <summary>The operation reorders phonological rules.</summary>
    RuleOrder,

    /// <summary>A Source approval, which names its word in its payload.</summary>
    SourceApproval,

    /// <summary>Paragraphs added to a Text, which name their own words and none of the Text's others.</summary>
    AppendedText,
}

/// <summary>The rule one operation kind is marked by.</summary>
/// <param name="Family">How the kind is treated.</param>
/// <param name="Reason">Why the kind is inert or unmarkable; null otherwise.</param>
public sealed record MarkRule(MarkFamily Family, string? Reason = null);

/// <summary>
/// One rule per operation kind. An operation kind is <c>group/class/verb</c>; a class names its default rule and the
/// fields of the class that no parse reads. A kind whose class has no entry has no rule, and is unmarkable.
/// </summary>
public static class MarkRules
{
    private sealed record ClassRule(MarkFamily Family, string? Reason, IReadOnlySet<string>? InertFields = null);

    private static ClassRule Follow(params string[] inertFields) => new(MarkFamily.Follow, null,
        InertFields: inertFields.ToHashSet(StringComparer.Ordinal));

    private static ClassRule Inert(string reason) => new(MarkFamily.Inert, reason);

    private static ClassRule Unmarkable(string reason) => new(MarkFamily.Unmarkable, reason);

    private static ClassRule Direct() => new(MarkFamily.DirectWords, null);

    private const string Alphabet = "alphabet: a change to the sound inventory or a writing system changes how every word segments";

    private const string UnlistedName = "a name is read by a parse only through Strata, which is checked for the whole Proposal";

    private static readonly IReadOnlyDictionary<string, ClassRule> Classes = new Dictionary<string, ClassRule>(StringComparer.Ordinal)
    {
        // Lexicon. Glosses, notes and examples are read by no parse; StratumNames covers headwords that Strata lists.
        ["lexical/lexEntry"] = Follow("bibliography", "citationForm", "comment", "summaryDefinition", "literalMeaning",
            "restrictions", "dialectLabels", "doNotPublishIn", "doNotShowMainEntryIn", "etymology", "pronunciations"),
        // A sense reaches HC through its MSA; only glosses, notes and classifications are listed as read by no parse.
        ["lexical/lexSense"] = Follow("anthroCodes", "anthroNote", "definition", "dialectLabels", "discourseNote", "doNotPublishIn",
            "domainTypes", "examples", "generalNote", "gloss", "grammarNote", "phonologyNote", "semanticDomains",
            "semanticsNote", "senseType", "socioLinguisticsNote", "status", "usageTypes"),
        ["lexical/lexDb"] = Follow(),
        ["lexical/lexEntryRef"] = Follow(),
        ["lexical/lexEntryInflType"] = Follow("glossAppend", "glossPrepend"),
        ["lexical/moAffixProcess"] = Follow(),
        ["lexical/lexEtymology"] = Inert("an etymology is read by no parse"),
        ["lexical/lexPronunciation"] = Inert("a pronunciation is read by no parse"),
        ["lexical/lexExampleSentence"] = Inert("an example sentence is read by no parse"),
        ["lexical/reversalIndexEntry"] = Inert("a reversal index entry is read by no parse"),

        // Morphology.
        ["grammar/moForm"] = Follow(),
        ["grammar/moAffixForm"] = Follow(),
        ["grammar/moAffixAllomorph"] = Follow(),
        ["grammar/moStemAllomorph"] = Follow(),
        ["grammar/moAffixProcess"] = Follow(),
        ["grammar/moCopyFromInput"] = Follow(),
        ["grammar/moInsertNC"] = Follow(),
        ["grammar/moInsertPhones"] = Follow(),
        ["grammar/moModifyFromInput"] = Follow(),
        ["grammar/moStemMsa"] = Follow(),
        ["grammar/moDerivAffMsa"] = Follow(),
        ["grammar/moInflAffMsa"] = Follow(),
        ["grammar/moUnclassifiedAffixMsa"] = Follow(),
        ["grammar/moAdhocProhib"] = Follow(),
        ["grammar/moAlloAdhocProhib"] = Follow(),
        ["grammar/moMorphAdhocProhib"] = Follow(),
        ["grammar/moCompoundRule"] = Follow(),
        ["grammar/moEndoCompound"] = Follow(),
        ["grammar/moInflClass"] = Follow("name", "abbreviation"),
        ["grammar/moInflAffixSlot"] = Follow("name"),
        ["grammar/moInflAffixTemplate"] = Follow(),
        ["grammar/moStemName"] = Follow("name", "abbreviation"),
        ["grammar/moMorphData"] = Follow(),
        ["grammar/partOfSpeech"] = Follow("name", "abbreviation", "inflectableFeats"),
        ["grammar/moStratum"] = Unmarkable("stratum: a stratum's rules and order bound no referrer"),

        // Phonology, other than the alphabet.
        ["grammar/phPhonData"] = Follow(),
        ["grammar/phEnvironment"] = Follow("name"),
        ["grammar/phNaturalClass"] = Follow("name"),
        ["grammar/phNCSegments"] = Follow(),
        ["grammar/phNCFeatures"] = Follow(),
        ["grammar/phSegmentRule"] = Follow(),
        ["grammar/phRegularRule"] = Follow(),
        ["grammar/phMetathesisRule"] = Follow(),
        ["grammar/phSegRuleRHS"] = Follow(),
        ["grammar/phPhonRuleFeat"] = Follow(),
        ["grammar/phFeatureConstraint"] = Follow(),
        ["grammar/phIterationContext"] = Follow(),
        ["grammar/phSequenceContext"] = Follow(),
        ["grammar/phSimpleContextNC"] = Follow(),
        ["grammar/phSimpleContextSeg"] = Follow(),
        ["grammar/phSimpleContextBdry"] = Follow(),
        ["grammar/phPhoneme"] = Unmarkable(Alphabet),
        ["grammar/phPhonemeSet"] = Unmarkable(Alphabet),
        ["grammar/phCode"] = Unmarkable(Alphabet),
        ["grammar/phTerminalUnit"] = Unmarkable(Alphabet),
        ["writingSystems/langProject"] = Unmarkable(Alphabet),

        // Features.
        ["grammar/fsFeatureSystem"] = Follow(),
        ["grammar/fsFeatDefn"] = Follow("name"),
        ["grammar/fsClosedFeature"] = Follow(),
        ["grammar/fsSymFeatVal"] = Follow("name"),
        ["grammar/fsFeatStruc"] = Follow(),
        ["grammar/fsFeatStrucType"] = Follow(),
        ["grammar/fsClosedValue"] = Follow(),
        ["grammar/fsFeatureSpecification"] = Follow(),

        // Lists. A list item reaches a parse only as an exception feature.
        ["lists/cmPossibility"] = Follow("name", "abbreviation", "description", "motifSourceKind", "motifSourceStatus",
            "motifSourceVersification"),
        ["lists/cmPossibilityList"] = Follow("abbreviation"),

        // Words and texts name their words directly.
        ["analysis/answer"] = Inert("an Answer record changes nothing a parse reads"),
        ["analysis/decisionEvidence"] = Direct(),
        ["analysis/langProject"] = Direct(),
        ["analysis/stTxtPara"] = Direct(),
        ["analysis/wfiAnalysis"] = Direct(),
        ["analysis/wfiMorphBundle"] = Direct(),
        ["analysis/wfiWordform"] = Direct(),
        ["texts/langProject"] = Direct(),
        ["system/stText"] = Direct(),
        ["text/setParagraphs"] = Direct(),
        ["text/setRichString"] = Direct(),
        ["texts/segment"] = Inert("a text note is read by no parse"),

        // Sources and everything else a parse does not read.
        ["customField/addReference"] = Inert("HC reads no custom field"),
        ["customField/clearAlternative"] = Inert("HC reads no custom field"),
        ["customField/clearInteger"] = Inert("HC reads no custom field"),
        ["customField/clearReference"] = Inert("HC reads no custom field"),
        ["customField/clearString"] = Inert("HC reads no custom field"),
        ["customField/removeReference"] = Inert("HC reads no custom field"),
        ["customField/setAlternative"] = Inert("HC reads no custom field"),
        ["customField/setInteger"] = Inert("HC reads no custom field"),
        ["customField/setReference"] = Inert("HC reads no custom field"),
        ["customField/setString"] = Inert("HC reads no custom field"),
        ["guide/section"] = Inert("a Grammar Guide section is read by no parse"),
        ["guide/pattern"] = Inert("an ambiguity pattern in the Grammar Guide is read by no parse"),
        ["guide/source"] = Inert("a typed source in the Grammar Guide Sources list is read by no parse"),
        ["project/langProject"] = Inert("a project description is read by no parse"),
        ["styles/style"] = Inert("a style is read by no parse"),
        ["system/rnGenericRec"] = Inert("a notebook record is read by no parse"),
        ["system/rnResearchNbk"] = Inert("a notebook record is read by no parse"),
    };

    private static readonly IReadOnlyDictionary<string, MarkRule> Kinds = new Dictionary<string, MarkRule>(StringComparer.Ordinal)
    {
        ["grammar/moMorphData/setNoDefaultCompounding"] = new(MarkFamily.Unmarkable,
            "noDefaultCompounding: the setting turns the default compounding rules on or off, and no query member names it"),
        ["grammar/moMorphData/setMaxRoots"] = new(MarkFamily.Unmarkable,
            "maxRoots: the setting bounds how many stems any word holds, and no query member names it"),
        ["grammar/moMorphData/setDelReapps"] = new(MarkFamily.Unmarkable,
            "delReapps: the setting bounds how many extra times a deletion rule may reapply, and no query member names it"),
        ["grammar/catalogSourceId/set"] = new(MarkFamily.Inert,
            "catalogSourceId is glossing and export metadata read by no parse"),
        ["grammar/catalogSourceId/clear"] = new(MarkFamily.Inert,
            "catalogSourceId is glossing and export metadata read by no parse"),
        [TextOccurrenceAnalysisOperationKinds.Set] = new(MarkFamily.Inert,
            "setting a Segment occurrence's analysis or gloss changes interlinear display and is read by no parse"),
        [WfiMorphBundleSenseOperationKinds.Set] = new(MarkFamily.Inert,
            "a morph bundle's sense link changes interlinear glossing and is read by no parse"),
        ["grammar/moMorphData/setCompoundRuleMaxApps"] = new(MarkFamily.Unmarkable,
            "compoundRuleMaxApps: the count bounds how often a rule applies inside one word, and no query member asks that"),
        ["writingSystems/langProject/setHomographWs"] = new(MarkFamily.Inert,
            "homograph numbers reach a parse only through Strata, which is checked for the whole Proposal"),
        ["lexical/lexEntry/moveSenses"] = new(MarkFamily.Inert, "sense order changes display only, not parsing"),
        [LexSenseSensesOperationKinds.Create] = new(MarkFamily.Inert,
            "a subsense belongs to an existing sense, so it cannot alter variant inheritance or MSA presence"),
        ["grammar/partOfSpeech/moveAffixTemplates"] = new(MarkFamily.Inert, "template list order is read by no parse"),
        ["grammar/moInflAffixTemplate/setName"] = new(MarkFamily.Inert, UnlistedName),
        ["grammar/moInflAffixTemplate/clearName"] = new(MarkFamily.Inert, UnlistedName),
        ["grammar/phSegmentRule/setName"] = new(MarkFamily.Inert, UnlistedName),
        ["grammar/phSegmentRule/clearName"] = new(MarkFamily.Inert, UnlistedName),
        ["grammar/phPhonData/movePhonRules"] = new(MarkFamily.RuleOrder),
        ["grammar/phPhonData/createPhonemeSets"] = new(MarkFamily.Unmarkable, Alphabet),
        [LangProjectTextsAppendOperationKinds.Append] = new(MarkFamily.AppendedText),
        [LangProjectTextsTagOperationKinds.Add] = new(MarkFamily.Inert, "a Text tag is read by no parse"),
        [LangProjectTextsGenreOperationKinds.Restore] = new(MarkFamily.Inert, "a Text's Genre is read by no parse"),
        [LangProjectTextsDeleteOperationKinds.Delete] = new(MarkFamily.Inert, "a Text is no grammar"),
        ["scripture/source/approveOccurrence"] = new(MarkFamily.SourceApproval),
        ["scripture/source/clearOccurrence"] = new(MarkFamily.Unmarkable, "a cleared Source approval names no word"),
        ["scripture/source/create"] = new(MarkFamily.Inert, "a Source's metadata is read by no parse"),
        ["scripture/source/setName"] = new(MarkFamily.Inert, "a Source's metadata is read by no parse"),
        ["scripture/source/setContext"] = new(MarkFamily.Inert, "a Source's metadata is read by no parse"),
        ["scripture/source/setPath"] = new(MarkFamily.Inert, "a Source's metadata is read by no parse"),
        ["scripture/source/setStatus"] = new(MarkFamily.Inert, "a Source's metadata is read by no parse"),
        ["scripture/source/setVersification"] = new(MarkFamily.Inert, "a Source's metadata is read by no parse"),
    };

    private static readonly string[] VerbPrefixes =
        ["addRef", "removeRef", "replaceRef", "retarget", "append", "create", "delete", "clear", "move", "set"];

    /// <summary>The rule for <paramref name="kind"/>; null when its class has no rule.</summary>
    public static MarkRule? For(string kind)
    {
        if (Kinds.TryGetValue(kind, out var exact)) return exact;
        var (key, verb) = Split(kind);
        if (!Classes.TryGetValue(key, out var rule)) return null;
        var field = Field(verb);
        if (rule.Family == MarkFamily.Follow && rule.InertFields is { } inert && inert.Contains(field))
            return new(MarkFamily.Inert, field + " is read by no parse");
        return new(rule.Family, rule.Reason);
    }

    /// <summary>The <c>group/class</c> part of every kind the table names a class for.</summary>
    internal static IEnumerable<string> ClassKeys => Classes.Keys;

    /// <summary>Every exact kind the table overrides a class rule for.</summary>
    internal static IEnumerable<string> KindKeys => Kinds.Keys;

    private static (string Key, string Verb) Split(string kind)
    {
        var parts = kind.Split('/');
        return parts.Length >= 3 ? (parts[0] + "/" + parts[1], string.Join('/', parts[2..])) : (kind, "");
    }

    private static string Field(string verb)
    {
        foreach (var prefix in VerbPrefixes)
            if (verb.StartsWith(prefix, StringComparison.Ordinal) && verb.Length > prefix.Length && char.IsUpper(verb[prefix.Length]))
                return char.ToLowerInvariant(verb[prefix.Length]) + verb[(prefix.Length + 1)..];
        return verb;
    }

    /// <summary>Marks one operation against both sides.</summary>
    internal static OperationMarks Mark(OperationEnvelope operation, MarkContext context)
    {
        var rule = For(operation.Kind);
        OperationMarks Done(OperationDisposition disposition, string? reason, MarkQuery? query = null, IEnumerable<string>? words = null) =>
            new(operation.OperationId.Value, operation.Kind, disposition, reason, query,
                [.. (words ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
        if (rule is null) return Done(OperationDisposition.Unmarkable, "no mark rule for operation kind " + operation.Kind);
        var written = operation.Kind == LangProjectTextsOperationKinds.Create ? operation.EntityId
            : rule.Family == MarkFamily.AppendedText ? operation.Target : null;
        if (written is { } textId &&
            context.After.ServiceLocator.ObjectRepository.TryGetObject(textId.ToGuid(), out var found) &&
            found is SIL.LCModel.IText writtenText && !CountedTexts.Counts(writtenText))
            return Done(OperationDisposition.Inert, "a Text Motif writes itself is not evidence");
        if (EditsProse(operation, context)) return Done(OperationDisposition.Inert, "the text of this field is read by no parse");
        switch (rule.Family)
        {
            case MarkFamily.Inert: return Done(OperationDisposition.Inert, rule.Reason);
            case MarkFamily.AppendedText:
                var appended = ObjectMarks.AppendedWords(context.After, TextAppendPayload.Parse(operation.After!.Value));
                return appended.Count > 0 ? Done(OperationDisposition.DirectWords, null, words: appended)
                    : Done(OperationDisposition.Unmarkable, "the operation names no word either grammar holds");
            case MarkFamily.Unmarkable: return Done(OperationDisposition.Unmarkable, rule.Reason);
            case MarkFamily.SourceApproval:
                return operation.After is { ValueKind: JsonValueKind.Object } payload && payload.TryGetProperty("word", out var word) &&
                    word.ValueKind == JsonValueKind.String && word.GetString() is { Length: > 0 } text
                    ? Done(OperationDisposition.DirectWords, null, words: [SIL.Motif.Contract.Dispositions.WordTypeKey.Of(text)])
                    : Done(OperationDisposition.Unmarkable, "a Source approval names no word");
        }
        var sides = context.Sides.Select(cache => (Cache: cache, Found: new Collector())).ToArray();
        if (rule.Family == MarkFamily.RuleOrder) RuleOrder(operation, sides[0].Cache, sides[1].Cache, sides);
        else Follow(operation, rule, sides);

        var unmarkable = sides.SelectMany(side => side.Found.Unmarkable).Distinct(StringComparer.Ordinal).ToArray();
        if (unmarkable.Length > 0) return Done(OperationDisposition.Unmarkable, unmarkable[0]);
        if (rule.Family == MarkFamily.DirectWords)
        {
            var words = sides.SelectMany(side => side.Found.Words).ToArray();
            if (words.Length > 0) return Done(OperationDisposition.DirectWords, null, words: words);
            // Only a Guide section's prose is inert; any other no-word case stays unbounded (#1757).
            return sides.Any(side => side.Found.NonCorpusText) && sides.SelectMany(side => side.Found.Inert).FirstOrDefault() is { } inert
                ? Done(OperationDisposition.Inert, inert)
                : Done(OperationDisposition.Unmarkable, "the operation names no word either grammar holds");
        }
        if (sides.All(side => side.Found.Resolved == 0))
            return Done(OperationDisposition.Unmarkable, "the operation names no object either grammar holds");
        // FieldWorks builds the default compounding rules only while there are no compound rules (HCLoader).
        if (sides.Any(side => side.Found.Marks.Keys.Any(key => key.Kind == MarkKind.CompoundRule)) &&
            sides[0].Found.Marks.Keys.Where(key => key.Kind == MarkKind.CompoundRule).ToHashSet()
                .SetEquals(sides[1].Found.Marks.Keys.Where(key => key.Kind == MarkKind.CompoundRule)) is false)
            foreach (var side in sides) side.Found.Add(MarkKind.CompoundDefault, null);
        if (!context.KeepNamedClasses) ObjectMarks.DropUnchangedNamedClasses(sides);
        var before = sides[0].Found.Marks;
        var after = sides[1].Found.Marks;
        if (before.Count == 0 && after.Count == 0)
        {
            // Inert only on a reason a walk cited; a followed operation that marks nothing is not bounded.
            var cited = sides.SelectMany(side => side.Found.Inert).FirstOrDefault();
            return cited is null
                ? Done(OperationDisposition.Unmarkable, "the operation marks no object and cites no reason it is inert")
                : Done(OperationDisposition.Inert, cited);
        }
        return Done(OperationDisposition.Marked, null, Query(operation, Primary(operation), Objects(before, after), Objects(after, before)));
    }

    // No parser reads these fields, nor can they be a Text's body; an unknown owner or field goes to the walk.
    private static bool EditsProse(OperationEnvelope operation, MarkContext context)
    {
        var paragraphs = operation.Kind == TextParagraphsOperationKinds.Set;
        if (!paragraphs && operation.Kind != TextRichStringOperationKinds.Set) return false;
        if (operation.Target?.ToGuid() is not { } owner || operation.After is not { ValueKind: JsonValueKind.Object } payload ||
            !payload.TryGetProperty("field", out var member) || member.ValueKind != JsonValueKind.String ||
            member.GetString() is not { } field) return false;
        var known = paragraphs
            ? TextParagraphFields.Names.Contains(field) || field.StartsWith(TextParagraphFields.CustomPrefix, StringComparison.Ordinal)
            : TextRichStringFields.Names.Contains(field);
        return known && context.Sides.Any(cache => cache.ServiceLocator.ObjectRepository.TryGetObject(owner, out _));
    }

    private static Guid? Primary(OperationEnvelope operation) =>
        (operation.EntityId ?? operation.Target)?.ToGuid();

    private static MarkQuery Query(OperationEnvelope operation, Guid? primary, IReadOnlyList<MarkedObject> before,
        IReadOnlyList<MarkedObject> after) =>
        new(operation.OperationId.Value + "/" + (primary ?? Guid.Empty).ToString("D"), operation.OperationId.Value, before, after);

    // One side's marks in one order: wire kind, then id text, both ordinal.
    private static IReadOnlyList<MarkedObject> Objects(IReadOnlyDictionary<(MarkKind Kind, Guid? Id), bool> own,
        IReadOnlyDictionary<(MarkKind Kind, Guid? Id), bool> other)
    {
        var objects = own.Select(pair => (Key: pair.Key, MayBeAbsent: !pair.Value))
            .Concat(other.Keys.Where(key => !own.ContainsKey(key)).Select(key => (Key: key, MayBeAbsent: true)));
        return [.. objects.Select(item => new MarkedObject(MarkKinds.Wire(item.Key.Kind), item.Key.Id?.ToString("D"), item.MayBeAbsent))
            .OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal)];
    }

    private static bool IsContainer(ICmObject obj) =>
        obj is IMoMorphData or IPhPhonData or ILexDb or ILangProject or IFsFeatureSystem or ICmPossibilityList or IPartOfSpeech;

    private static bool IsTemplateSlotEdit(string kind) => kind is
        "grammar/moInflAffixTemplate/addRefPrefixSlots" or
        "grammar/moInflAffixTemplate/removeRefPrefixSlots" or
        "grammar/moInflAffixTemplate/movePrefixSlots" or
        "grammar/moInflAffixTemplate/addRefSuffixSlots" or
        "grammar/moInflAffixTemplate/removeRefSuffixSlots" or
        "grammar/moInflAffixTemplate/moveSuffixSlots";

    private static void Follow(OperationEnvelope operation, MarkRule rule, (LcmCache Cache, Collector Found)[] sides)
    {
        if (IsTemplateSlotEdit(operation.Kind) && TryMarkTemplateSlotEdit(operation, sides))
            return;
        var objects = AffectedMarks.OperationObjects(operation);
        var (_, verb) = Split(operation.Kind);
        var targetId = operation.Target?.ToGuid();
        // A create or list move names its owning list only to say where; moveToOwner moves the target POS.
        var containerVerb = operation.EntityId is not null ||
            (verb.StartsWith("move", StringComparison.Ordinal) && verb != "moveToOwner") ||
            verb.EndsWith("DefaultInflectionClass", StringComparison.Ordinal);
        var baseline = sides[0].Cache.ServiceLocator.ObjectRepository;
        var environmentOnly = ObjectMarks.EnvironmentListEdit(operation, sides.Select(side => side.Cache).ToArray());
        var newEntryPart = ObjectMarks.IsPartOfNewEntry(targetId, sides[0].Cache, sides[1].Cache);
        var positionEdit = operation.Kind is "grammar/moAffixAllomorph/addRefPosition" or "grammar/moAffixAllomorph/removeRefPosition" &&
            targetId is { } formId && sides.Any(side => side.Cache.ServiceLocator.ObjectRepository.TryGetObject(formId, out var obj) && obj is IMoForm { Owner: ILexEntry });
        var reshaped = rule.Family == MarkFamily.Follow
            ? ObjectMarks.TemplatesOfSlotsStartingOrStoppingToLoad([.. objects.Select(item => item.Id)], sides[0].Cache, sides[1].Cache)
            : [];
        foreach (var (cache, found) in sides)
        {
            var repository = cache.ServiceLocator.ObjectRepository;
            foreach (var id in reshaped)
                if (repository.TryGetObject(id, out var template))
                    ObjectMarks.Walk(cache, template, found, WalkMode.Target);
            foreach (var (id, deep) in objects)
            {
                if (!repository.TryGetObject(id, out var obj)) continue;
                found.Resolved++;
                if (id == operation.EntityId?.ToGuid() && obj is IPhPhonContext { Owner: IPhPhonData } && !baseline.TryGetObject(id, out _))
                {
                    found.Inert.Add("a new context no Baseline object refers to is read by no parse");
                    continue;
                }
                // The allomorph itself stands for its environment list edit: the environment's own mark covers it.
                if (id == environmentOnly) continue;
                // The new entry's mark covers every word a link on its new form can change.
                if (newEntryPart && !deep && obj is IPhEnvironment) continue;
                // A position edit names only the infix (and any template it loads), not unrelated users of the environment.
                if (positionEdit && !deep && obj is IPhEnvironment) continue;
                if (id == targetId && containerVerb && IsContainer(obj))
                {
                    if (obj is IPartOfSpeech { DefaultInflectionClassRA: { } current } && verb.EndsWith("DefaultInflectionClass", StringComparison.Ordinal))
                        ObjectMarks.Walk(cache, current, found, WalkMode.Target);
                    continue;
                }
                if (rule.Family == MarkFamily.DirectWords || deep)
                    ObjectMarks.Walk(cache, obj, found, deep ? WalkMode.Target : WalkMode.Reference);
                else ObjectMarks.Walk(cache, obj, found, WalkMode.Reference);
            }
        }
    }

    private static bool TryMarkTemplateSlotEdit(OperationEnvelope operation, (LcmCache Cache, Collector Found)[] sides)
    {
        if (operation.Target?.ToGuid() is not { } templateId) return false;
        if (operation.After is not { ValueKind: JsonValueKind.Object } payload ||
            !payload.TryGetProperty("member", out var member) ||
            member.ValueKind != JsonValueKind.String ||
            !Contract.Ids.CanonicalId.TryParse(member.GetString(), out var memberId))
            return false;
        var slotId = memberId.ToGuid();

        var (beforeCache, beforeFound) = sides[0];
        var (afterCache, afterFound) = sides[1];
        beforeCache.ServiceLocator.ObjectRepository.TryGetObject(templateId, out var beforeTemplateObj);
        afterCache.ServiceLocator.ObjectRepository.TryGetObject(templateId, out var afterTemplateObj);
        beforeCache.ServiceLocator.ObjectRepository.TryGetObject(slotId, out var beforeSlotObj);
        afterCache.ServiceLocator.ObjectRepository.TryGetObject(slotId, out var afterSlotObj);

        var beforeTemplate = beforeTemplateObj as IMoInflAffixTemplate;
        var afterTemplate = afterTemplateObj as IMoInflAffixTemplate;
        var beforeSlot = beforeSlotObj as IMoInflAffixSlot;
        var afterSlot = afterSlotObj as IMoInflAffixSlot;
        if ((beforeTemplate is null && afterTemplate is null) || (beforeSlot is null && afterSlot is null)) return false;

        static bool SlotHasEffect(IMoInflAffixSlot? slot) =>
            slot is not null && (ObjectMarks.HasAnyMsa(slot) ||
                (!slot.Optional && slot.ReferringObjects.OfType<ILexEntryInflType>().Any()));

        var anyEnabled = beforeTemplate is { Disabled: false } || afterTemplate is { Disabled: false };
        var anySlotEffect = SlotHasEffect(beforeSlot) || SlotHasEffect(afterSlot);
        if (!anyEnabled || !anySlotEffect)
        {
            foreach (var (cache, found) in sides)
            {
                if (cache.ServiceLocator.ObjectRepository.TryGetObject(templateId, out _)) found.Resolved++;
                if (cache.ServiceLocator.ObjectRepository.TryGetObject(slotId, out _)) found.Resolved++;
                found.Inert.Add(!anyEnabled
                    ? "a slot change on a disabled affix template is read by no parse"
                    : "an empty affix slot is read by no parse");
            }
            return true;
        }

        if (operation.Kind is "grammar/moInflAffixTemplate/movePrefixSlots" or "grammar/moInflAffixTemplate/moveSuffixSlots")
        {
            if (beforeTemplate is not { Disabled: false } || afterTemplate is not { Disabled: false } ||
                beforeSlot is null || afterSlot is null)
                return false;
            MarkSlotAffixes(beforeCache, beforeSlot, beforeFound);
            MarkSlotAffixes(afterCache, afterSlot, afterFound);
            return true;
        }

        foreach (var (cache, found) in sides)
        {
            if (cache.ServiceLocator.ObjectRepository.TryGetObject(templateId, out var obj) &&
                obj is IMoInflAffixTemplate template)
            {
                found.Resolved++;
                ObjectMarks.Walk(cache, template, found, WalkMode.Target);
            }
        }
        return true;
    }

    private static void MarkSlotAffixes(LcmCache cache, IMoInflAffixSlot slot, Collector found)
    {
        found.Resolved += 2;
        foreach (var affix in slot.ReferringObjects.OfType<IMoInflAffMsa>())
            ObjectMarks.Walk(cache, affix, found, WalkMode.Target);
        if (!slot.Optional)
            foreach (var inflType in slot.ReferringObjects.OfType<ILexEntryInflType>())
                ObjectMarks.Walk(cache, inflType, found, WalkMode.Target);
    }

    // A moved rule and every rule it passes: those whose order against it differs between the two grammars.
    private static void RuleOrder(OperationEnvelope operation, LcmCache before, LcmCache after,
        (LcmCache Cache, Collector Found)[] sides)
    {
        var moved = operation.After is { ValueKind: JsonValueKind.Object } payload && payload.TryGetProperty("member", out var member) &&
            member.ValueKind == JsonValueKind.String && Contract.Ids.CanonicalId.TryParse(member.GetString(), out var id)
            ? id.ToGuid() : (Guid?)null;
        if (moved is null) return;
        var order = (LcmCache cache) => cache.LangProject.PhonologicalDataOA?.PhonRulesOS.Select(rule => rule.Guid).ToList() ?? [];
        var (was, now) = (order(before), order(after));
        var passed = new HashSet<Guid> { moved.Value };
        if (was.IndexOf(moved.Value) is var from and >= 0 && now.IndexOf(moved.Value) is var to and >= 0)
            foreach (var rule in was.Intersect(now).Where(rule => rule != moved.Value))
                if (Math.Sign(was.IndexOf(rule) - from) != Math.Sign(now.IndexOf(rule) - to)) passed.Add(rule);
        foreach (var (cache, found) in sides)
            foreach (var rule in passed)
                if (cache.ServiceLocator.ObjectRepository.TryGetObject(rule, out var obj))
                {
                    found.Resolved++;
                    ObjectMarks.Walk(cache, obj, found, WalkMode.Target);
                }
    }
}
