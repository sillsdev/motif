using SIL.Motif.Worker.Store;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// The Black record of a Proposal: which rung of Andy Black's mechanism ladder it uses and what
/// was tried below it, or one exemption category and why the ladder does not apply. This type parses the request,
/// serialises the record kept with the Proposal, and checks a stated exemption against the Proposal's operations.
/// </summary>
public static class BlackRecords
{
    /// <summary>The ladder has six rungs (plugin/skills/grammar-discovery-loop/references/mechanism-ladder.md).</summary>
    public const int Rungs = 6;

    /// <summary>The wire name of a mechanism record.</summary>
    public const string Mechanism = "mechanism";

    /// <summary>The wire name of an exemption record.</summary>
    public const string NotApplicable = "not-applicable";

    /// <summary>A fix to something already proposed or applied; it may touch grammar but names its target.</summary>
    public const string BugFix = "bug-fix";

    /// <summary>A removal or merge only.</summary>
    public const string Cleanup = "cleanup";

    /// <summary>Entries and stems only.</summary>
    public const string Lexicon = "lexicon";

    /// <summary>Senses only.</summary>
    public const string Senses = "senses";

    /// <summary>Glosses only.</summary>
    public const string Glosses = "glosses";

    /// <summary>The Guide, Sources, Texts, metadata and the active parser setting only.</summary>
    public const string Guide = "guide";

    /// <summary>What <c>word-decision import</c> staged, and nothing else.</summary>
    public const string WordDecision = "word-decision";

    /// <summary>Every exemption category, in the order the owner listed them.</summary>
    public static IReadOnlyList<string> Categories { get; } = [BugFix, Cleanup, Lexicon, Senses, Glosses, Guide, WordDecision];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Reads the stored text of a record, or null when none is set or it does not read.</summary>
    public static BlackRecordView? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<BlackRecordView>(json, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The text stored with the Proposal.</summary>
    public static string Write(BlackRecordView record) => JsonSerializer.Serialize(record, Json);

    /// <summary>
    /// Builds the record a request describes, or says what is wrong with it. A bug-fix target is only named here; the
    /// caller checks that it exists.
    /// </summary>
    public static (BlackRecordView? Record, string? Problem) Parse(SetBlackRecordRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mechanism = request.Rung is not null || !string.IsNullOrWhiteSpace(request.Section) || request.Tried is { Count: > 0 };
        var exempt = !string.IsNullOrWhiteSpace(request.NotApplicable) || !string.IsNullOrWhiteSpace(request.Reason) ||
            !string.IsNullOrWhiteSpace(request.Corrects);
        if (mechanism == exempt)
            return (null, "Give either the mechanism (--rung, --section and --tried) or an exemption (--not-applicable and --reason), not both and not neither.");
        return mechanism ? ParseMechanism(request) : ParseExemption(request);
    }

    private static (BlackRecordView?, string?) ParseMechanism(SetBlackRecordRequest request)
    {
        if (request.Rung is not { } rung || rung is < 1 or > Rungs)
            return (null, $"The rung is a number from 1 to {Rungs}: 1 categories and co-occurrence, 2 phonological variation, 3 inflection classes and stem names, 4 exception features, 5 separate templates or entries, 6 ad hoc rules.");
        if (string.IsNullOrWhiteSpace(request.Section))
            return (null, "Name the section of Black's text that supports the rung, such as --section 3.1.");
        var tried = new List<BlackRungTried>();
        foreach (var text in request.Tried ?? [])
        {
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon < 1 || !int.TryParse(text.AsSpan(0, colon).Trim(), out var lower) || string.IsNullOrWhiteSpace(text[(colon + 1)..]))
                return (null, $"A rung tried reads <rung>:<why it failed>, such as \"1:the suffix attaches to every verb\"; '{text}' does not.");
            if (lower < 1 || lower >= rung)
                return (null, $"Rung {lower} is not below rung {rung}; list only the lower rungs you tried.");
            if (tried.Any(entry => entry.Rung == lower)) return (null, $"Rung {lower} is listed twice.");
            tried.Add(new BlackRungTried(lower, OneLine(text[(colon + 1)..])));
        }
        var missing = Enumerable.Range(1, rung - 1).Where(lower => tried.All(entry => entry.Rung != lower)).ToList();
        if (missing.Count > 0)
            return (null, $"Rung {rung} needs every lower rung tried and why it failed; missing: {string.Join(", ", missing)}. Add --tried \"{missing[0]}:<why it failed>\".");
        return (new BlackRecordView(Mechanism, rung, OneLine(request.Section), [.. tried.OrderBy(entry => entry.Rung)], null, null, null), null);
    }

    private static (BlackRecordView?, string?) ParseExemption(SetBlackRecordRequest request)
    {
        var category = request.NotApplicable?.Trim().ToLowerInvariant();
        if (category is null || !Categories.Contains(category))
            return (null, $"The exemption category is one of {string.Join(", ", Categories)}.");
        if (string.IsNullOrWhiteSpace(request.Reason))
            return (null, "Give a one-line reason the ladder does not apply, with --reason.");
        var corrects = request.Corrects?.Trim();
        if (category == BugFix && string.IsNullOrEmpty(corrects))
            return (null, "A bug-fix names the applied Proposal it corrects, with --corrects.");
        if (category != BugFix && !string.IsNullOrEmpty(corrects))
            return (null, "Only a bug-fix names what it corrects.");
        return (new BlackRecordView(NotApplicable, null, null, [], category, OneLine(request.Reason), corrects), null);
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The rungs tried, as the item fields keep them.</summary>
    public static IReadOnlyList<int> TriedRungs(BlackRecordView record) => [.. record.Tried.Select(entry => entry.Rung).OrderBy(rung => rung)];

    /// <summary>The record in one line, as an item's intent and a message show it.</summary>
    public static string Describe(BlackRecordView record) => record.Kind == Mechanism
        ? $"Black rung {record.Rung}, section {record.Section}" +
          (record.Tried.Count == 0 ? "" : "; tried " + string.Join("; ", record.Tried.Select(entry => $"rung {entry.Rung}: {entry.WhyFailed}")))
        : $"Black not applicable ({record.Category}): {record.Reason}" + (record.Corrects is null ? "" : $"; corrects {record.Corrects}");

    // ---- Exemptions checked against operations ------------------------------------------------------------------

    /// <summary>Why one operation breaks the exemption a Proposal states, with the operation named.</summary>
    /// <param name="OperationId">The offending operation's id.</param>
    /// <param name="Kind">Its operation kind.</param>
    /// <param name="Title">What a person calls it.</param>
    /// <param name="Rule">What the exemption allows, in a sentence.</param>
    public sealed record Violation(string OperationId, string Kind, string Title, string Rule);

    // Groups whose operations edit the grammar or the dictionary, where a cleanup may only remove or merge.
    private static readonly HashSet<string> CleanupGroups = new(StringComparer.Ordinal) { "grammar", "lexical", "lists" };

    // Grammar classes that hold a stem's analysis or lexeme form.
    private static readonly HashSet<string> StemSideClasses = new(StringComparer.Ordinal)
    {
        "moStemMsa", "moMorphSynAnalysis", "moForm",
    };

    // Verbs of a stem analysis that use the inflection-class, exception-feature, slot or feature mechanism.
    private static readonly HashSet<string> StemMechanismVerbs = new(StringComparer.Ordinal)
    {
        "setInflectionClass", "clearInflectionClass", "inflectionClass",
        "createMsFeatures", "deleteMsFeatures", "msFeatures",
        "addRefProdRestrict", "removeRefProdRestrict", "prodRestrict",
        "addRefSlots", "removeRefSlots", "slots",
    };

    // Feature-structure classes a stem analysis owns; creating one under a new stem is part of its analysis.
    private static readonly HashSet<string> FeatureValueClasses = new(StringComparer.Ordinal)
    {
        "fsFeatStruc", "fsFeatureSpecification", "fsClosedValue", "fsComplexValue", "fsSymbolicValue", "fsNegatedValue",
    };

    /// <summary>
    /// Grammar label-only operations that change no parse reading (all <c>Inert</c> in <see cref="Affected.MarkRules"/>).
    /// Note: <c>phNaturalClass/{setAbbreviation,clearAbbreviation}</c> are intentionally excluded because environment
    /// strings reference natural class abbreviations.
    /// </summary>
    public static IReadOnlySet<string> ParseNeutralGrammarLabelKinds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        MoInflClassNameOperationKinds.SetName, MoInflClassNameOperationKinds.ClearName,
        MoInflClassAbbreviationOperationKinds.SetAbbreviation, MoInflClassAbbreviationOperationKinds.ClearAbbreviation,
        MoInflAffixSlotNameOperationKinds.SetName, MoInflAffixSlotNameOperationKinds.ClearName,
        MoStemNameNameOperationKinds.SetName, MoStemNameNameOperationKinds.ClearName,
        MoStemNameAbbreviationOperationKinds.SetAbbreviation, MoStemNameAbbreviationOperationKinds.ClearAbbreviation,
        PhEnvironmentNameOperationKinds.SetName, PhEnvironmentNameOperationKinds.ClearName,
        PhNaturalClassNameOperationKinds.SetName, PhNaturalClassNameOperationKinds.ClearName,
        FsFeatDefnNameOperationKinds.SetName, FsFeatDefnNameOperationKinds.ClearName,
        FsSymFeatValNameOperationKinds.SetName, FsSymFeatValNameOperationKinds.ClearName,
    };

    // A cleanup or guide record may rename these, but their names place them in strata, so they need a Trial.
    private static readonly HashSet<string> StratumNamedLabelKinds = new(StringComparer.Ordinal)
    {
        MoInflAffixTemplateNameOperationKinds.SetName, MoInflAffixTemplateNameOperationKinds.ClearName,
        PhSegmentRuleNameOperationKinds.SetName, PhSegmentRuleNameOperationKinds.ClearName,
    };

    /// <summary>The kind that creates a lexical entry; what an entry owns is created under it.</summary>
    public const string CreateEntryKind = "lexical/lexDb/createEntries";

    /// <summary>
    /// Whether an id is a grammar list (exception features, parts of speech) or sits in one: true, false, or null when the
    /// project cannot say. Operations on the possibility lists are classified by this, not by which composer made them.
    /// </summary>
    public delegate bool? GrammarListLookup(string id);

    /// <summary>A phonological environment's raw <c>StringRepresentation</c> text, or null when unknown.</summary>
    public delegate string? EnvironmentTextLookup(string id);

    /// <summary>Whether an id is a stem form or stem-family morph type: true, false, or null when unknown.</summary>
    public delegate bool? StemLookup(string id);

    /// <summary>Whether the draft has an operation whose class depends on the list it belongs to.</summary>
    public static bool NeedsListOwnership(DraftDocument draft) =>
        draft.Operations.Any(operation => operation.Kind.StartsWith("lists/", StringComparison.Ordinal));

    /// <summary>Whether the draft edits or creates a <c>moForm</c>, which may be a stem form or an affix form.</summary>
    public static bool NeedsStemLookup(DraftDocument draft) =>
        draft.Operations.Any(operation =>
            operation.Kind.StartsWith("grammar/moForm/", StringComparison.Ordinal) ||
            IsCreateFormKind(operation.Kind));

    private static bool IsCreateFormKind(string kind) =>
        kind is "lexical/lexEntry/createLexemeForm" or "lexical/lexEntry/createAlternateForms";

    /// <summary>Whether the draft adds a phonological environment reference that cleanup must match against a removal.</summary>
    public static bool NeedsEnvironmentLookup(DraftDocument draft) =>
        draft.Operations.Any(IsAddRefPhoneEnv);

    /// <summary>
    /// Whether an operation kind adds to or edits what the mechanism ladder governs: a rule, template, slot, allomorph or
    /// alternate, prohibition, inflection class, stem name or exception feature. Read from the kind's own shape
    /// (<c>group/class/verb</c>, ADR 0013): the whole <c>grammar</c> group except a stem's analysis and lexeme form, the
    /// alternate-form kinds of an entry, and an affix process. A stem analysis's own class, feature, exception-feature
    /// and slot verbs are the mechanism when the stem already exists; <see cref="FirstViolation"/> decides that case.
    /// </summary>
    public static bool EditsGrammar(string kind)
    {
        var parts = (kind ?? "").Split('/');
        if (parts.Length < 3) return false;
        if (parts[0] == "grammar") return !StemSideClasses.Contains(parts[1]);
        if (parts[0] == "lexical" && parts[1] is "moAffixProcess" or "lexEntryInflType") return true;
        return parts[0] == "lexical" && parts[1] == "lexEntry" && parts[2].Contains("AlternateForm", StringComparison.Ordinal);
    }

    /// <summary>Whether an operation kind removes or merges something: a delete, a remove (of an object or a reference), a retire or a merge.</summary>
    public static bool RemovesOrMerges(string kind)
    {
        var verb = (kind ?? "")[((kind ?? "").LastIndexOf('/') + 1)..];
        return verb == "merge" || verb.StartsWith("delete", StringComparison.Ordinal) ||
            verb.StartsWith("remove", StringComparison.Ordinal) || verb.StartsWith("retire", StringComparison.Ordinal);
    }

    private static string Verb(string kind) => kind[(kind.LastIndexOf('/') + 1)..];

    private static string Class(string kind) => kind.Split('/') is { Length: > 1 } parts ? parts[1] : "";

    private static string CanonicalKey(string id) =>
        CanonicalId.TryParse(id, out var canonical) ? canonical.ToGuid().ToString("D") : id;

    // Ids this draft creates: under a new entry, in a grammar list, and in any other list.
    private static (HashSet<string> NewStem, HashSet<string> InGrammarList, HashSet<string> InOtherList) Scopes(
        DraftDocument draft, GrammarListLookup? lists, StemLookup? morphTypes)
    {
        var newStem = new HashSet<string>(StringComparer.Ordinal);
        var inGrammarList = new HashSet<string>(StringComparer.Ordinal);
        var inOtherList = new HashSet<string>(StringComparer.Ordinal);
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var operation in draft.Operations)
            {
                if (operation.EntityId is not { } created) continue;
                var target = operation.Target ?? "";
                var createdKey = CanonicalKey(created);
                var targetKey = CanonicalKey(target);
                if (IsCreateFormKind(operation.Kind))
                {
                    // Only a Draft-created form with a known stem morph type joins newStem.
                    if (MorphTypeId(operation) is { } morphTypeId && IsStem(morphTypeId, morphTypes) is true &&
                        newStem.Add(createdKey))
                        grew = true;
                }
                else if ((operation.Kind == CreateEntryKind || newStem.Contains(targetKey)) && newStem.Add(createdKey))
                {
                    grew = true;
                }
                if ((IsGrammarList(target, lists) == true || inGrammarList.Contains(target)) && inGrammarList.Add(created)) grew = true;
                if ((IsGrammarList(target, lists) == false || inOtherList.Contains(target)) && inOtherList.Add(created)) grew = true;
            }
        }
        return (newStem, inGrammarList, inOtherList);
    }

    private static bool? IsGrammarList(string id, GrammarListLookup? lists) => lists?.Invoke(id);

    private static bool? IsStem(string id, StemLookup? stems) => stems?.Invoke(id);

    /// <summary>Reads the morph-type id of a <c>moForm</c> morph-type edit or form-create operation.</summary>
    public static string? MorphTypeId(DraftOperation operation)
    {
        var key = operation.Kind switch
        {
            "grammar/moForm/editMorphType" or "lexical/lexEntry/createLexemeForm" or "lexical/lexEntry/createAlternateForms" => "morphType",
            "grammar/moForm/setMorphType" => "ref",
            _ => null,
        };
        return key is not null && operation.After.TryGetValue(key, out var value) &&
            value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;
    }

    // Whether the operation edits a grammar object, given what this draft creates.
    private static bool EditsGrammarHere(DraftOperation operation, HashSet<string> newStem, HashSet<string> inGrammarList,
        HashSet<string> inOtherList, GrammarListLookup? lists, StemLookup? stems, StemLookup? morphTypes)
    {
        var kind = operation.Kind;
        var target = operation.Target ?? "";
        var targetKey = CanonicalKey(target);
        var group = kind.Split('/')[0];
        if (group == "lists")
        {
            if (inGrammarList.Contains(target) || (operation.EntityId is { } own && inGrammarList.Contains(own))) return true;
            return !inOtherList.Contains(target) && IsGrammarList(target, lists) is not false;
        }
        if (group == "grammar" && Class(kind) == "moForm")
        {
            // Refuse affix or unknown morph types on editMorphType/setMorphType even on newly created forms.
            if (kind is "grammar/moForm/editMorphType" or "grammar/moForm/setMorphType" &&
                (MorphTypeId(operation) is not { } morphTypeId || IsStem(morphTypeId, morphTypes) is not true))
                return true;
            return !newStem.Contains(targetKey) && IsStem(target, stems) is not true;
        }
        if (group == "grammar" && StemSideClasses.Contains(Class(kind)))
            return Class(kind) == "moStemMsa" && StemMechanismVerbs.Contains(Verb(kind)) && !newStem.Contains(targetKey);
        if (group == "grammar" && FeatureValueClasses.Contains(Class(kind))) return !newStem.Contains(targetKey);
        return EditsGrammar(kind);
    }

    /// <summary>
    /// The first operation that does more than the stated exemption allows, or null. A Mechanism record allows everything.
    /// A bug-fix may edit or delete what exists but not create a grammar object.
    /// </summary>
    public static Violation? FirstViolation(BlackRecordView record, DraftDocument draft, GrammarListLookup? lists = null,
        EnvironmentTextLookup? environments = null, StemLookup? stems = null, StemLookup? morphTypes = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(draft);
        if (record.Kind != NotApplicable) return null;
        if (record.Category == WordDecision) return FirstNotImported(draft);
        var (newStem, inGrammarList, inOtherList) = Scopes(draft, lists, morphTypes);
        foreach (var operation in draft.Operations)
        {
            var group = operation.Kind.Split('/')[0];
            // Which parser FieldWorks runs is a setting: it changes no parse Motif makes.
            if (record.Category == Guide && operation.Kind == MoMorphDataActiveParserOperationKinds.Set) continue;
            // CatalogSourceId is glossing/export metadata read by no parse.
            if (record.Category is Glosses or Guide &&
                operation.Kind is CatalogSourceIdOperationKinds.Set or CatalogSourceIdOperationKinds.Clear) continue;
            if (record.Category is Cleanup or Guide && (ParseNeutralGrammarLabelKinds.Contains(operation.Kind) ||
                    StratumNamedLabelKinds.Contains(operation.Kind)))
                continue;
            if (record.Category == BugFix)
            {
                if (CreatesGrammarObject(operation, inGrammarList, inOtherList, lists))
                    return Of(operation, "a bug-fix may edit or delete what exists but not create a rule, template, slot, allomorph or " +
                        "alternate, inflection class, feature, exception feature, phonological rule or environment");
            }
            else if (record.Category == Cleanup)
            {
                if (CleanupGroups.Contains(group) && !RemovesOrMerges(operation.Kind) &&
                    !IsIdenticalEnvironmentRepoint(operation, draft, environments))
                    return Of(operation, "a cleanup may only remove or merge");
            }
            else if (EditsGrammarHere(operation, newStem, inGrammarList, inOtherList, lists, stems, morphTypes))
                return Of(operation, $"a {record.Category} Proposal may not add or edit a rule, template, slot, allomorph or alternate, " +
                    "prohibition, inflection class, stem name or exception feature, or change an existing stem's inflection class, " +
                    "features, exception features or slots");
        }
        return null;
    }

    // The Draft's record of who staged each operation is what tells an imported decision from any other edit.
    private static Violation? FirstNotImported(DraftDocument draft)
    {
        var imported = draft.ComposerProvenance
            .Where(entry => entry.TryGetProperty("composer", out var composer) &&
                composer.GetString() == ComposerVerbNames.WordDecisionComposer)
            .SelectMany(entry => entry.GetProperty("operationIds").EnumerateArray().Select(id => id.GetString()!))
            .ToHashSet(StringComparer.Ordinal);
        return draft.Operations.FirstOrDefault(operation => !imported.Contains(operation.OperationId)) is { } other
            ? Of(other, "a word-decision Proposal holds only what word-decision import staged")
            : null;
    }

    private static bool IsAddRefPhoneEnv(DraftOperation operation) =>
        operation.Kind is "grammar/moAffixAllomorph/addRefPhoneEnv" or "grammar/moStemAllomorph/addRefPhoneEnv";

    private static bool IsPhoneEnvRef(DraftOperation operation) =>
        IsAddRefPhoneEnv(operation) ||
        operation.Kind is "grammar/moAffixAllomorph/removeRefPhoneEnv" or "grammar/moStemAllomorph/removeRefPhoneEnv";

    /// <summary>Reads the canonical member id of a phonological-environment reference operation.</summary>
    public static string? EnvironmentMemberId(DraftOperation operation) =>
        IsPhoneEnvRef(operation) && operation.After.TryGetValue("member", out var member) &&
        member.ValueKind == System.Text.Json.JsonValueKind.String
            ? member.GetString()
            : null;

    // Pairs addRefPhoneEnv with removeRefPhoneEnv of identical StringRepresentation.
    private static bool IsIdenticalEnvironmentRepoint(DraftOperation addOp, DraftDocument draft,
        EnvironmentTextLookup? environments)
    {
        if (environments is null || addOp.Target is not { } target || !IsAddRefPhoneEnv(addOp)) return false;
        if (!CanonicalId.TryParse(target, out var targetId)) return false;
        if (EnvironmentMemberId(addOp) is not { } addedId ||
            !CanonicalId.TryParse(addedId, out var addedCanonical) ||
            environments(addedId) is not { } addedText ||
            string.IsNullOrWhiteSpace(addedText))
            return false;
        var removeKind = addOp.Kind.Replace("/addRefPhoneEnv", "/removeRefPhoneEnv", StringComparison.Ordinal);
        return draft.Operations.Any(removeOp =>
            removeOp.Kind == removeKind &&
            removeOp.Target is { } removeTarget &&
            CanonicalId.TryParse(removeTarget, out var removeTargetId) &&
            removeTargetId.ToGuid() == targetId.ToGuid() &&
            EnvironmentMemberId(removeOp) is { } removedId &&
            CanonicalId.TryParse(removedId, out var removedCanonical) &&
            removedCanonical.ToGuid() != addedCanonical.ToGuid() &&
            environments(removedId) is { } removedText &&
            string.Equals(removedText, addedText, StringComparison.Ordinal));
    }

    // A create of something EditsGrammar names, or a create in a grammar list.
    private static bool CreatesGrammarObject(DraftOperation operation, HashSet<string> inGrammarList, HashSet<string> inOtherList,
        GrammarListLookup? lists)
    {
        var kind = operation.Kind;
        if (!Verb(kind).StartsWith("create", StringComparison.Ordinal)) return false;
        if (kind.StartsWith("lists/", StringComparison.Ordinal))
            return EditsGrammarHere(operation, [], inGrammarList, inOtherList, lists, null, null);
        return EditsGrammar(kind) && !FeatureValueClasses.Contains(Class(kind));
    }

    private static Violation Of(DraftOperation operation, string rule) =>
        new(operation.OperationId, operation.Kind, ChangeVocabulary.Of(operation.Kind).Title, rule);
}
