using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>An entry a Draft not yet applied would create, reduced to what makes two entries the same analysis.</summary>
/// <param name="Entry">The entry's id.</param>
/// <param name="Form">The lexeme form.</param>
/// <param name="MorphType">The morph type id.</param>
/// <param name="Category">The grammatical info's category id.</param>
/// <param name="ToCategory">The category a derivational affix makes, else null.</param>
/// <param name="Gloss">The sense's gloss.</param>
/// <param name="Detail">The slots, classes, features and environments, in <see cref="DuplicateEntryGuard.DetailNames"/> order.</param>
/// <param name="Origin">Where the entry comes from, such as "Draft 'a'".</param>
/// <param name="ProposalId">The id of the stored Proposal or Draft that would add the entry, or null when it comes from elsewhere.</param>
public sealed record PendingEntry(Guid Entry, string Form, Guid MorphType, Guid Category, Guid? ToCategory, string Gloss,
    IReadOnlyList<string> Detail, string Origin, string? ProposalId = null);

/// <summary>An existing entry that shares a new entry's form, morph type, category and gloss.</summary>
/// <param name="Entry">The existing entry's id.</param>
/// <param name="Origin">Where it comes from: the project, a Draft or a Proposal.</param>
/// <param name="Form">The shared form.</param>
/// <param name="Gloss">The shared gloss.</param>
/// <param name="Differs">What differs, empty when the whole analysis is the same.</param>
/// <param name="ProposalId">The id of the stored Proposal or Draft that holds the entry, or null when the project does.</param>
public sealed record EntryMatch(Guid Entry, string Origin, string Form, string Gloss, IReadOnlyList<string> Differs, string? ProposalId = null)
{
    /// <summary>True when nothing differs, so the parser would read the entry's words twice.</summary>
    public bool Identical => Differs.Count == 0;
}

/// <summary>A refusal to author an entry that duplicates an existing one.</summary>
public sealed class DuplicateEntryRefusal(string message, IReadOnlyDictionary<string, string> facts)
    : ProposalRefusalException(RefusalCodes.AuthorLexicalEntryDuplicate, FailureReason.Refused, message, facts);

/// <summary>Stops a new entry whose whole analysis repeats an existing one, since the parser would read each of its words twice.</summary>
public static class DuplicateEntryGuard
{
    /// <summary>The names of the parts of an analysis beyond form, morph type, category and gloss, in the order <see cref="PendingEntry.Detail"/> holds them.</summary>
    public static readonly IReadOnlyList<string> DetailNames =
        ["slots", "inflection class", "exception features", "inflection features", "inflection classes", "environments", "kind", "from parts of speech"];

    private static readonly AsyncLocal<Scope?> Current = new();

    private sealed record Scope(Func<IReadOnlyList<PendingEntry>> Pending, Func<Guid, string?> OriginOf, EntryLookup? Lookup)
    {
        public List<EntryMatch> NearMatches { get; } = [];
    }

    /// <summary>Makes <paramref name="pending"/> and the origin names visible to every entry authored until disposed.</summary>
    /// <param name="pending">Entries other Drafts would create, read only when an entry is authored.</param>
    /// <param name="originOf">Names the Draft an entry in the scratch project came from, or null when it is the project's own.</param>
    /// <param name="lookup">The entries by lexeme form, when the caller keeps them across scopes and reports every change.</param>
    public static IDisposable Begin(Func<IReadOnlyList<PendingEntry>> pending, Func<Guid, string?> originOf,
        EntryLookup? lookup = null)
    {
        var previous = Current.Value;
        Current.Value = new Scope(pending, originOf, lookup);
        return new Restore(previous);
    }

    /// <summary>Checks entries authored until disposed against the project's own entries only.</summary>
    public static IDisposable BeginProjectOnly(EntryLookup? lookup = null) => Begin(() => [], _ => null, lookup);

    /// <summary>The near-matches entries authored in the current scope found since the last call; each is a warning, never a refusal.</summary>
    public static IReadOnlyList<EntryMatch> TakeNearMatches()
    {
        if (Current.Value is not { } scope) return [];
        var taken = scope.NearMatches.ToArray();
        scope.NearMatches.Clear();
        return taken;
    }

    private sealed class Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    private static string Join(IEnumerable<string> items) => string.Join(",", items.Order(StringComparer.Ordinal));

    private static string Ids(IEnumerable<Guid>? ids) => Join((ids ?? []).Select(id => id.ToString("D")));

    private static string Features(IEnumerable<(Guid Feature, Guid Value)>? choices) =>
        Join((choices ?? []).Select(choice => choice.Feature.ToString("D") + ":" + choice.Value.ToString("D")));

    private static string[] IntentDetail(AuthorLexicalEntryIntent intent) =>
    [
        Ids(intent.Msa.Slots?.Select(id => id.ToGuid())),
        intent.Msa.InflectionClass is { } cls ? cls.ToGuid().ToString("D") : "",
        Ids(intent.Msa.ExceptionFeatures?.Select(id => id.ToGuid())),
        Features(intent.Msa.InflFeats?.Select(choice => (choice.Feature.ToGuid(), choice.Value.ToGuid()))),
        Ids(intent.InflectionClasses?.Select(id => id.ToGuid())),
        Ids(intent.Environments?.Select(id => id.ToGuid())),
        intent.Msa.Kind.ToString(),
        Ids(intent.Msa.FromPartsOfSpeech?.Select(id => id.ToGuid())),
    ];

    /// <summary>An entry about to be authored, in the form the duplicate test compares with later entries of one batch.</summary>
    public static PendingEntry PendingOf(AuthorLexicalEntryIntent intent, Guid entry, string origin) =>
        new(entry, intent.Form, intent.MorphType.ToGuid(), intent.Msa.Category.ToGuid(), intent.Msa.ToCategory?.ToGuid(), intent.Gloss,
            IntentDetail(intent), origin);

    private static string[] EntryDetail(ILexEntry entry, IMoMorphSynAnalysis? msa)
    {
        var form = entry.LexemeFormOA;
        return
        [
            Ids((msa as IMoInflAffMsa)?.SlotsRC.Select(slot => slot.Guid)),
            (msa as IMoStemMsa)?.InflectionClassRA?.Guid.ToString("D") ?? "",
            Ids((msa as IMoStemMsa)?.ProdRestrictRC.Select(item => item.Guid)),
            Features(((msa as IMoInflAffMsa)?.InflFeatsOA ?? (msa as IMoStemMsa)?.MsFeaturesOA)?.FeatureSpecsOC.OfType<IFsClosedValue>()
                .Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null).Select(spec => (spec.FeatureRA.Guid, spec.ValueRA.Guid))),
            Ids((form as IMoAffixAllomorph)?.InflectionClassesRC.Select(item => item.Guid)),
            Ids(form switch
            {
                IMoAffixAllomorph affix => affix.PhoneEnvRC.Select(item => item.Guid),
                IMoStemAllomorph stem => stem.PhoneEnvRC.Select(item => item.Guid),
                _ => [],
            }),
            KindOf(msa),
            Ids((msa as IMoStemMsa)?.FromPartsOfSpeechRC.Select(item => item.Guid)),
        ];
    }

    private static string KindOf(IMoMorphSynAnalysis? msa) => msa switch
    {
        IMoStemMsa => nameof(LexicalEntryMsaKind.Stem),
        IMoInflAffMsa => nameof(LexicalEntryMsaKind.Inflectional),
        IMoDerivAffMsa => nameof(LexicalEntryMsaKind.Derivational),
        IMoUnclassifiedAffixMsa => nameof(LexicalEntryMsaKind.Unclassified),
        _ => "",
    };

    // A stem stating no features is compared without them: record import cannot write them on a copy.
    private static string[] Differences(IReadOnlyList<string> existing, IReadOnlyList<string> authored, AuthorLexicalEntryIntent intent)
    {
        var unstated = intent.Msa.Kind == LexicalEntryMsaKind.Stem && intent.Msa.InflFeats is not { Count: > 0 };
        return DetailNames.Where((name, at) => existing[at] != authored[at] && !(unstated && name == "inflection features")).ToArray();
    }

    /// <summary>The entries the project or a pending Draft already has with the new entry's form, morph type, gloss and category.</summary>
    /// <param name="cache">The project to read.</param>
    /// <param name="intent">The entry to be authored.</param>
    /// <param name="creating">The id the new entry will have, so it never matches itself.</param>
    /// <param name="pending">Entries other Drafts would create.</param>
    /// <param name="originOf">Names the Draft an entry in the scratch project came from, or null when it is the project's own.</param>
    /// <param name="lookup">The entries by lexeme form, kept by a caller that checks many; else the lexicon is read here.</param>
    public static IReadOnlyList<EntryMatch> Matches(LcmCache cache, AuthorLexicalEntryIntent intent, Guid? creating,
        IReadOnlyList<PendingEntry> pending, Func<Guid, string?> originOf, EntryLookup? lookup = null)
    {
        lookup ??= new EntryLookup();
        var form = intent.Form.Normalize(NormalizationForm.FormC);
        var gloss = intent.Gloss.Normalize(NormalizationForm.FormC).Trim();
        var morph = intent.MorphType.ToGuid();
        var category = intent.Msa.Category.ToGuid();
        var to = intent.Msa.ToCategory?.ToGuid();
        var detail = IntentDetail(intent);
        var ws = cache.WritingSystemFactory.GetWsFromStr(intent.FormWritingSystem);
        var analysisWs = cache.WritingSystemFactory.GetWsFromStr(intent.AnalysisWritingSystem);
        var found = new List<EntryMatch>();
        foreach (var entry in lookup.Entries(cache, ws, form))
        {
            var existing = entry.LexemeFormOA;
            if (entry.Guid == creating) continue;
            // The parser does not read an abstract form, so it repeats nothing.
            if (existing is null || existing.IsAbstract || existing.MorphTypeRA?.Guid != morph ||
                existing.Form.get_String(ws).Text?.Normalize(NormalizationForm.FormC) != form) continue;
            foreach (var sense in entry.SensesOS)
            {
                if (sense.Gloss.get_String(analysisWs).Text?.Normalize(NormalizationForm.FormC).Trim() != gloss) continue;
                var (from, makes) = CategoriesOf(sense.MorphoSyntaxAnalysisRA);
                if (from != category || makes != to) continue;
                found.Add(new EntryMatch(entry.Guid, originOf(entry.Guid) ?? "the project", form, gloss,
                    Differences(EntryDetail(entry, sense.MorphoSyntaxAnalysisRA), detail, intent)));
            }
        }
        // Several matching entries are reported in the lexicon's order.
        if (found.Count > 1 && found.Any(match => match.Entry != found[0].Entry))
        {
            var matched = found.Select(match => match.Entry).ToHashSet();
            var order = cache.LangProject.LexDbOA.Entries.Where(entry => matched.Contains(entry.Guid))
                .Select((entry, position) => (entry.Guid, position)).ToDictionary(item => item.Guid, item => item.position);
            found = found.OrderBy(match => order[match.Entry]).ToList();
        }
        foreach (var other in lookup.Pending(pending, form))
            if (other.Entry != creating &&
                other.Gloss.Normalize(NormalizationForm.FormC).Trim() == gloss &&
                other.MorphType == morph && other.Category == category && other.ToCategory == to)
                found.Add(new EntryMatch(other.Entry, other.Origin, form, gloss, Differences(other.Detail, detail, intent), other.ProposalId));
        // An entry with two matching senses is one finding, and an identical one outranks a near one.
        return found.GroupBy(match => match.Entry).Select(group => group.OrderBy(match => match.Differs.Count).First()).ToArray();
    }

    /// <summary>The entries a Draft's operations create, with the facts the duplicate test reads.</summary>
    public static IReadOnlyList<PendingEntry> PendingFrom(IReadOnlyList<OperationEnvelope> operations, string origin, string? proposalId = null)
    {
        var senseOwner = new Dictionary<string, string>(StringComparer.Ordinal);
        var senseMsa = new Dictionary<string, string>(StringComparer.Ordinal);
        var glosses = new Dictionary<string, string>(StringComparer.Ordinal);
        var forms = new Dictionary<string, (string Text, string MorphType)>(StringComparer.Ordinal);
        var formOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var categories = new Dictionary<string, (string From, string? To)>(StringComparer.Ordinal);
        var slots = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var classOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var exceptions = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var hostCategories = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var structureOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var specStructure = new Dictionary<string, string>(StringComparer.Ordinal);
        var specFeature = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var specValue = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var formClasses = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var formEnvironments = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = new HashSet<string>(StringComparer.Ordinal);
        var abstractForms = new HashSet<string>(StringComparer.Ordinal);
        void Add(Dictionary<string, List<Guid>> into, string key, string? member)
        {
            if (member is null || !CanonicalId.TryParse(member, out var id)) return;
            if (!into.TryGetValue(key, out var list)) into[key] = list = [];
            list.Add(id.ToGuid());
        }
        foreach (var operation in operations)
        {
            var target = operation.Target?.Value;
            var after = operation.After;
            if (operation.Kind == LexDbEntriesOperationKinds.Create && operation.EntityId is { } entry) entries.Add(entry.Value);
            else if (operation.Kind == LexEntrySensesOperationKinds.Create && operation.EntityId is { } sense && target is not null)
                senseOwner[sense.Value] = target;
            else if (operation.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm && target is not null && after is { } payload &&
                     payload.TryGetProperty("text", out var text) && payload.TryGetProperty("morphType", out var morph))
            {
                forms[target] = (text.GetString() ?? "", morph.GetString() ?? "");
                if (operation.EntityId is { } formId) formOf[target] = formId.Value;
            }
            else if (operation.Kind == MoFormIsAbstractOperationKinds.SetIsAbstract && target is not null && after is { } abstractPayload &&
                     abstractPayload.TryGetProperty("value", out var isAbstract) && isAbstract.ValueKind == JsonValueKind.True)
                abstractForms.Add(target);
            else if (operation.Kind == LexicalSenseOperationKinds.SetGloss && target is not null && after is { } glossPayload &&
                     glossPayload.TryGetProperty("text", out var gloss))
                glosses[target] = gloss.GetString() ?? "";
            else if (operation.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis && target is not null &&
                     after is { } msaPayload && msaPayload.TryGetProperty("ref", out var msa))
                senseMsa[target] = msa.GetString() ?? "";
            else if (operation.Kind == MoInflAffMsaSlotsOperationKinds.AddRefSlots && target is not null && after is { } slotPayload &&
                     slotPayload.TryGetProperty("member", out var slot))
                Add(slots, target, slot.GetString());
            else if (operation.Kind == MoStemMsaProdRestrictOperationKinds.AddRefProdRestrict && target is not null && after is { } restrictPayload &&
                     restrictPayload.TryGetProperty("member", out var restriction))
                Add(exceptions, target, restriction.GetString());
            else if (operation.Kind == MoStemMsaFromPartsOfSpeechOperationKinds.AddRefFromPartsOfSpeech && target is not null && after is { } hostPayload &&
                     hostPayload.TryGetProperty("member", out var host))
                Add(hostCategories, target, host.GetString());
            else if (operation.Kind == MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses && target is not null &&
                     after is { } classPayload && classPayload.TryGetProperty("member", out var member))
                Add(formClasses, target, member.GetString());
            else if ((operation.Kind == MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv ||
                      operation.Kind == MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv) && target is not null &&
                     after is { } environmentPayload && environmentPayload.TryGetProperty("member", out var environment))
                Add(formEnvironments, target, environment.GetString());
            else if ((operation.Kind == MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats ||
                      operation.Kind == MoStemMsaMsFeaturesOperationKinds.CreateMsFeatures) && target is not null && operation.EntityId is { } structure)
                structureOf[target] = structure.Value;
            else if (operation.Kind == FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs && target is not null && operation.EntityId is { } spec)
                specStructure[spec.Value] = target;
            else if (operation.Kind == FsFeatureSpecificationFeatureOperationKinds.SetFeature && target is not null && after is { } featurePayload &&
                     featurePayload.TryGetProperty("ref", out var feature) && CanonicalId.TryParse(feature.GetString(), out var featureId))
                specFeature[target] = featureId.ToGuid();
            else if (operation.Kind == FsClosedValueValueOperationKinds.SetValue && target is not null && after is { } valuePayload &&
                     valuePayload.TryGetProperty("ref", out var value) && CanonicalId.TryParse(value.GetString(), out var valueId))
                specValue[target] = valueId.ToGuid();
            else if (target is not null && after is { } refPayload && refPayload.TryGetProperty("ref", out var category) &&
                     category.GetString() is { } categoryId)
            {
                if (operation.Kind is MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech or MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech
                    or MoUnclassifiedAffixMsaPartOfSpeechOperationKinds.SetPartOfSpeech or MoDerivAffMsaFromPartOfSpeechOperationKinds.SetFromPartOfSpeech)
                {
                    categories[target] = (categoryId, categories.GetValueOrDefault(target).To);
                    kinds[target] = operation.Kind switch
                    {
                        MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech => nameof(LexicalEntryMsaKind.Stem),
                        MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech => nameof(LexicalEntryMsaKind.Inflectional),
                        MoUnclassifiedAffixMsaPartOfSpeechOperationKinds.SetPartOfSpeech => nameof(LexicalEntryMsaKind.Unclassified),
                        _ => nameof(LexicalEntryMsaKind.Derivational),
                    };
                }
                else if (operation.Kind == MoDerivAffMsaToPartOfSpeechOperationKinds.SetToPartOfSpeech)
                    categories[target] = (categories.GetValueOrDefault(target).From ?? "", categoryId);
                else if (operation.Kind == MoStemMsaInflectionClassOperationKinds.SetInflectionClass) classOf[target] = categoryId;
            }
        }
        var found = new List<PendingEntry>();
        foreach (var (sense, owner) in senseOwner)
        {
            if (!entries.Contains(owner) || !forms.TryGetValue(owner, out var form) || !glosses.TryGetValue(sense, out var gloss) ||
                !senseMsa.TryGetValue(sense, out var msaId) || !categories.TryGetValue(msaId, out var pair) || pair.From.Length == 0)
                continue;
            if (!CanonicalId.TryParse(owner, out var entryId) || !CanonicalId.TryParse(form.MorphType, out var morphId) ||
                !CanonicalId.TryParse(pair.From, out var fromId)) continue;
            Guid? to = pair.To is not null && CanonicalId.TryParse(pair.To, out var toId) ? toId.ToGuid() : null;
            var formKey = formOf.GetValueOrDefault(owner) ?? "";
            if (abstractForms.Contains(formKey)) continue;
            var structureKey = structureOf.GetValueOrDefault(msaId);
            var choices = structureKey is null ? [] : specStructure.Where(item => item.Value == structureKey)
                .Where(item => specFeature.ContainsKey(item.Key) && specValue.ContainsKey(item.Key))
                .Select(item => (specFeature[item.Key], specValue[item.Key])).ToArray();
            string[] detail =
            [
                Ids(slots.GetValueOrDefault(msaId)),
                classOf.TryGetValue(msaId, out var classId) && CanonicalId.TryParse(classId, out var parsedClass) ? parsedClass.ToGuid().ToString("D") : "",
                Ids(exceptions.GetValueOrDefault(msaId)),
                Features(choices),
                Ids(formClasses.GetValueOrDefault(formKey)),
                Ids(formEnvironments.GetValueOrDefault(formKey)),
                kinds.GetValueOrDefault(msaId) ?? "",
                Ids(hostCategories.GetValueOrDefault(msaId)),
            ];
            found.Add(new PendingEntry(entryId.ToGuid(), form.Text, morphId.ToGuid(), fromId.ToGuid(), to, gloss, detail, origin, proposalId));
        }
        return found;
    }

    /// <summary>Throws <see cref="DuplicateEntryRefusal"/> when <paramref name="intent"/> repeats an entry already there, and records a near-match as a warning.</summary>
    internal static void Require(LcmCache cache, AuthorLexicalEntryIntent intent, Guid? creating)
    {
        // Only a caller that opened a scope has chosen to stop duplicates.
        if (Current.Value is not { } scope || intent.Abstract) return;
        var pending = scope.Pending();
        var lookup = scope.Lookup ?? new EntryLookup();
        var matches = new[] { intent.Gloss }.Concat((intent.MoreSenses ?? []).Select(sense => sense.Gloss))
            .SelectMany(gloss => Matches(cache, intent with { Gloss = gloss }, creating, pending, scope.OriginOf, lookup))
            .GroupBy(match => match.Entry).Select(group => group.OrderBy(match => match.Differs.Count).First()).ToArray();
        if (matches.Where(match => match.Identical).ToArray() is { Length: > 0 } duplicates) Refuse(duplicates);
        scope.NearMatches.AddRange(matches);
    }

    private static (Guid? From, Guid? To) CategoriesOf(IMoMorphSynAnalysis? msa) => msa switch
    {
        IMoStemMsa stem => (stem.PartOfSpeechRA?.Guid, null),
        IMoInflAffMsa infl => (infl.PartOfSpeechRA?.Guid, null),
        IMoDerivAffMsa deriv => (deriv.FromPartOfSpeechRA?.Guid, deriv.ToPartOfSpeechRA?.Guid),
        IMoUnclassifiedAffixMsa other => (other.PartOfSpeechRA?.Guid, null),
        _ => (null, null),
    };

    /// <summary>The words that name each of <paramref name="matches"/> and where it comes from.</summary>
    public static string Describe(IEnumerable<EntryMatch> matches) =>
        string.Join("; ", matches.Select(match => $"entry {CanonicalId.FromGuid(match.Entry).Value} from {match.Origin}"));

    private static void Refuse(IReadOnlyList<EntryMatch> duplicates)
    {
        var first = duplicates[0];
        var held = duplicates.FirstOrDefault(match => match.ProposalId is not null);
        var withdraw = held is null ? null : $"withdraw --proposal {held.ProposalId} --project <fwdata>";
        throw new DuplicateEntryRefusal(
            $"'AuthorLexicalEntry': {Describe(duplicates)} already has the form '{first.Form}', this category, the gloss '{first.Gloss}' and the same slots, classes, features and environments; " +
            "a second entry would make the parser read each of its words twice. Add a sense to the existing entry, or change the gloss, a slot, a class, a feature or an environment if this is a different morpheme." +
            (held is null ? "" : $" Proposal {held.ProposalId} has not been applied and adds that entry; to compose this again, withdraw it first with '{withdraw}'."),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["existingEntry"] = CanonicalId.FromGuid(first.Entry).Value,
                ["existingEntries"] = string.Join(",", duplicates.Select(match => CanonicalId.FromGuid(match.Entry).Value)),
                ["origin"] = first.Origin,
                ["form"] = first.Form,
                ["gloss"] = first.Gloss,
            }.WithPending(held?.ProposalId, withdraw));
    }

    private static Dictionary<string, string> WithPending(this Dictionary<string, string> facts, string? proposal, string? withdraw)
    {
        if (proposal is not null) facts["pendingProposal"] = proposal;
        if (withdraw is not null) facts["withdrawCommand"] = withdraw;
        return facts;
    }
}
