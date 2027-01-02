using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the creation of an endocentric or exocentric compound rule owned by the project's morphology data.</summary>
public static class CompoundRuleCreateOperationKinds
{
    public const string Create = "grammar/moMorphData/createCompoundRule";

#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationHandlerRegistry.Register(Create, CompoundRuleCreateHandler.Instance);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.MoMorphDataCompoundRules, false);
    }
#pragma warning restore CA2255
}

/// <summary>
/// The closed <c>after</c> payload: the rule kind, an optional name, the left and right member categories, which
/// member heads an endocentric rule, and the result category (required for an exocentric rule, an optional override
/// of the head's category for an endocentric one). Each member may name exception features, of which a stem needs
/// at least one to stand as that member (FieldWorks' member MSA Exception "Features"), and closed inflection features
/// (FieldWorks' member MSA <c>MsFeatures</c>, read by PanGloss #939 for endocentric non-head members). The rule may
/// name the inflection class the compound takes (the overriding MSA's of an endocentric rule, the result MSA's of an exocentric one).
/// </summary>
public sealed record CompoundRulePayload(string Kind, string? Name, CanonicalId Left, CanonicalId Right, bool HeadLast, CanonicalId? Result,
    IReadOnlyList<CanonicalId>? LeftExceptionFeatures = null, IReadOnlyList<CanonicalId>? RightExceptionFeatures = null,
    CanonicalId? ResultInflectionClass = null,
    IReadOnlyList<InflectionFeatureChoice>? LeftMemberFeatures = null,
    IReadOnlyList<InflectionFeatureChoice>? RightMemberFeatures = null)
{
    public const string Endocentric = "endocentric";
    public const string Exocentric = "exocentric";

    public static CompoundRulePayload Parse(JsonElement after, string kind)
    {
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["kind", "name", "left", "right", "headLast", "result",
            "leftExceptionFeatures", "rightExceptionFeatures", "resultInflectionClass", "leftFeatures", "rightFeatures"], kind);
        var ruleKind = ClosedPayloadParsing.GetRequiredString(after, "kind", kind);
        if (ruleKind is not (Endocentric or Exocentric))
            throw new InvalidOperationException($"'{kind}': kind must be endocentric or exocentric.");
        string? name = after.TryGetProperty("name", out _) ? ClosedPayloadParsing.GetRequiredString(after, "name", kind) : null;
        var headLast = ruleKind == Endocentric
            ? ClosedPayloadParsing.GetRequiredBoolean(after, "headLast", kind)
            : after.TryGetProperty("headLast", out _)
                ? throw new InvalidOperationException($"'{kind}': an exocentric rule has no head; headLast applies only to an endocentric rule.")
                : true;
        var result = after.TryGetProperty("result", out _) ? ClosedPayloadParsing.GetRequiredCanonicalId(after, "result", kind) : (CanonicalId?)null;
        if (ruleKind == Exocentric && result is null)
            throw new InvalidOperationException($"'{kind}': an exocentric rule needs a result category, since neither member heads it.");
        var resultClass = after.TryGetProperty("resultInflectionClass", out _)
            ? ClosedPayloadParsing.GetRequiredCanonicalId(after, "resultInflectionClass", kind) : (CanonicalId?)null;
        return new(ruleKind, name, ClosedPayloadParsing.GetRequiredCanonicalId(after, "left", kind),
            ClosedPayloadParsing.GetRequiredCanonicalId(after, "right", kind), headLast, result,
            Features(after, "leftExceptionFeatures", kind), Features(after, "rightExceptionFeatures", kind), resultClass,
            MemberFeatures(after, "leftFeatures", kind), MemberFeatures(after, "rightFeatures", kind));
    }

    private static IReadOnlyList<InflectionFeatureChoice>? MemberFeatures(JsonElement after, string property, string kind)
    {
        if (!after.TryGetProperty(property, out var array)) return null;
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            throw new InvalidOperationException($"'{kind}': {property} must be a non-empty array of feature/value objects.");
        var choices = array.EnumerateArray().Select(item =>
        {
            ClosedPayloadParsing.RequireObject(item, kind);
            ClosedPayloadParsing.RejectUnknownProperties(item, ["feature", "value"], kind);
            return new InflectionFeatureChoice(
                ClosedPayloadParsing.GetRequiredCanonicalId(item, "feature", kind),
                ClosedPayloadParsing.GetRequiredCanonicalId(item, "value", kind));
        }).ToArray();
        if (choices.Select(choice => choice.Feature.ToGuid()).Distinct().Count() != choices.Length)
            throw new InvalidOperationException($"'{kind}': {property} must not repeat a feature.");
        return choices;
    }

    private static IReadOnlyList<CanonicalId>? Features(JsonElement after, string property, string kind)
    {
        if (!after.TryGetProperty(property, out var array)) return null;
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            throw new InvalidOperationException($"'{kind}': {property} must be a non-empty array of exception feature ids.");
        var ids = array.EnumerateArray().Select(item =>
            item.ValueKind == JsonValueKind.String && CanonicalId.TryParse(item.GetString(), out var id)
                ? id : throw new InvalidOperationException($"'{kind}': {property} must hold canonical id strings.")).ToArray();
        if (ids.Select(id => id.ToGuid()).Distinct().Count() != ids.Length)
            throw new InvalidOperationException($"'{kind}': {property} must not repeat an id.");
        return ids;
    }
}

/// <summary>Checks, describes and builds a compound rule the way FieldWorks' two binary compound classes hold it.</summary>
public static class CompoundRule
{
    /// <summary>The categories, exception features, member inflection features and inflection class a payload names, resolved against the project.</summary>
    public readonly record struct Categories(IPartOfSpeech Left, IPartOfSpeech Right, IPartOfSpeech? Result,
        IReadOnlyList<ICmPossibility>? LeftFeatures = null, IReadOnlyList<ICmPossibility>? RightFeatures = null,
        IMoInflClass? ResultClass = null,
        IReadOnlyList<(IFsClosedFeature Feature, IFsSymFeatVal Value)>? LeftMemberFeatures = null,
        IReadOnlyList<(IFsClosedFeature Feature, IFsSymFeatVal Value)>? RightMemberFeatures = null);

    /// <summary>Resolves the named categories, refusing an unknown one and a rule the project already holds.</summary>
    public static Categories Check(LcmCache cache, CompoundRulePayload payload)
    {
        var morphData = cache.LangProject.MorphologicalDataOA ?? throw new CompoundRuleRefusal(
            RefusalCodes.CompoundRuleNoMorphologyData, "The project has no morphology data to own a compound rule.");
        var left = Resolve(cache, payload.Left, "left");
        var right = Resolve(cache, payload.Right, "right");
        var resultCategory = payload.Result is { } result ? Resolve(cache, result, "result") : null;
        var outputCategory = resultCategory ?? (payload.Kind == CompoundRulePayload.Exocentric || payload.HeadLast ? right : left);
        var categories = new Categories(left, right, resultCategory,
            ResolveFeatures(cache, payload.LeftExceptionFeatures, "left"), ResolveFeatures(cache, payload.RightExceptionFeatures, "right"),
            payload.ResultInflectionClass is { } classId ? ResolveClass(cache, classId, outputCategory) : null,
            ResolveMemberFeatures(cache, payload.LeftMemberFeatures),
            ResolveMemberFeatures(cache, payload.RightMemberFeatures));
        if (morphData.CompoundRulesOS.Any(existing => Same(existing, payload, categories)))
            throw new CompoundRuleRefusal(RefusalCodes.CompoundRuleDuplicate,
                $"A compound rule already exists: {Describe(payload, categories)}.");
        return categories;
    }

    /// <summary>Appends the rule, enabled, with its own member and result analyses, inside the caller's unit of work.</summary>
    public static void Create(LcmCache cache, IMoMorphData owner, Guid guid, CompoundRulePayload payload, Categories categories)
    {
        IMoBinaryCompoundRule rule;
        if (payload.Kind == CompoundRulePayload.Endocentric)
        {
            var endo = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create(guid);
            owner.CompoundRulesOS.Add(endo);
            endo.HeadLast = payload.HeadLast;
            // FieldWorks' parser loader dereferences the override MSA, so every endocentric rule owns one.
            endo.OverridingMsaOA = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(CreateIdentity.Derived(guid, "override"));
            endo.OverridingMsaOA.PartOfSpeechRA = categories.Result;
            endo.OverridingMsaOA.InflectionClassRA = categories.ResultClass;
            rule = endo;
        }
        else
        {
            var exo = cache.ServiceLocator.GetInstance<IMoExoCompoundFactory>().Create(guid);
            owner.CompoundRulesOS.Add(exo);
            exo.ToMsaOA = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(CreateIdentity.Derived(guid, "to"));
            exo.ToMsaOA.PartOfSpeechRA = categories.Result;
            exo.ToMsaOA.InflectionClassRA = categories.ResultClass;
            rule = exo;
        }
        rule.LeftMsaOA = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(CreateIdentity.Derived(guid, "left"));
        rule.LeftMsaOA.PartOfSpeechRA = categories.Left;
        rule.RightMsaOA = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(CreateIdentity.Derived(guid, "right"));
        rule.RightMsaOA.PartOfSpeechRA = categories.Right;
        foreach (var feature in categories.LeftFeatures ?? []) rule.LeftMsaOA.ProdRestrictRC.Add(feature);
        foreach (var feature in categories.RightFeatures ?? []) rule.RightMsaOA.ProdRestrictRC.Add(feature);
        SetMemberFeatures(cache, guid, "left", rule.LeftMsaOA, categories.LeftMemberFeatures);
        SetMemberFeatures(cache, guid, "right", rule.RightMsaOA, categories.RightMemberFeatures);
        rule.Disabled = false;
        if (!string.IsNullOrWhiteSpace(payload.Name))
            rule.Name.set_String(cache.DefaultAnalWs, payload.Name);
    }

    private static void SetMemberFeatures(LcmCache cache, Guid ruleGuid, string side, IMoStemMsa msa,
        IReadOnlyList<(IFsClosedFeature Feature, IFsSymFeatVal Value)>? features)
    {
        if (features is not { Count: > 0 }) return;
        var structure = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>()
            .Create(CreateIdentity.Derived(ruleGuid, $"{side}-features"));
        msa.MsFeaturesOA = structure;
        foreach (var (feature, value) in features.OrderBy(item => item.Feature.Guid))
        {
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>()
                .Create(CreateIdentity.Derived(ruleGuid, $"{side}-feature-{feature.Guid:N}"));
            structure.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feature;
            spec.ValueRA = value;
        }
    }

    /// <summary>The plain statement of what the rule joins and what it produces, for example
    /// "noun + noun makes a noun; the right member is the head".</summary>
    public static string Describe(CompoundRulePayload payload, Categories categories)
    {
        var left = Label(categories.Left);
        var right = Label(categories.Right);
        if (payload.Kind == CompoundRulePayload.Exocentric)
            return $"exocentric: {left} + {right} makes a {Label(categories.Result!)}; neither member is the head" + Restrictions(categories);
        var head = payload.HeadLast ? categories.Right : categories.Left;
        var result = categories.Result is { } overriding
            ? $"a {Label(overriding)} (overriding the head's category)"
            : $"a {Label(head)} (the head's category)";
        return $"endocentric: {left} + {right} makes {result}; the {(payload.HeadLast ? "right" : "left")} member is the head" +
            Restrictions(categories);
    }

    /// <summary>The category the compound has: the override or result category, else the head member's.</summary>
    internal static IPartOfSpeech? OutputCategory(IMoCompoundRule rule) => rule switch
    {
        IMoExoCompound exo => exo.ToMsaOA?.PartOfSpeechRA,
        IMoEndoCompound endo => endo.OverridingMsaOA?.PartOfSpeechRA
            ?? (endo.HeadLast ? endo.RightMsaOA?.PartOfSpeechRA : endo.LeftMsaOA?.PartOfSpeechRA),
        _ => null,
    };

    private static string Restrictions(Categories categories)
    {
        var parts = new List<string>();
        if (categories.LeftFeatures is { Count: > 0 } leftFeatures)
            parts.Add($"a left stem needs one of the exception features {Names(leftFeatures)}");
        if (categories.RightFeatures is { Count: > 0 } rightFeatures)
            parts.Add($"a right stem needs one of the exception features {Names(rightFeatures)}");
        if (categories.LeftMemberFeatures is { Count: > 0 } leftMemberFeatures)
            parts.Add($"a left stem has inflection features {FeatureNames(leftMemberFeatures)}");
        if (categories.RightMemberFeatures is { Count: > 0 } rightMemberFeatures)
            parts.Add($"a right stem has inflection features {FeatureNames(rightMemberFeatures)}");
        if (categories.ResultClass is { } resultClass)
            parts.Add($"the compound takes inflection class '{Label(resultClass)}'");
        return parts.Count == 0 ? "" : "; " + string.Join("; ", parts);
    }

    private static string FeatureNames(IReadOnlyList<(IFsClosedFeature Feature, IFsSymFeatVal Value)> features) =>
        string.Join(", ", features.OrderBy(item => item.Feature.Guid)
            .Select(item => $"'{Label(item.Feature)}:{Label(item.Value)}'"));

    private static string Names(IReadOnlyList<ICmPossibility> features) =>
        string.Join(", ", features.Select(feature => $"'{Label(feature)}'"));

    private static string Label(ICmObject item) => item switch
    {
        ICmPossibility possibility when possibility.Name.BestAnalysisAlternative?.Text is { Length: > 0 } text && text != "***" => text,
        _ => CanonicalId.FromGuid(item.Guid).Value,
    };

    /// <summary>
    /// Sentences saying the rule cannot yet match anything, because no entry holds a stem analysis in a member's
    /// category (or one of its subcategories) that carries one of the member's exception features, or explaining how
    /// FieldWorks and PanGloss handle stated member inflection features. Read at Dry Run, so earlier operations of
    /// the same Proposal count.
    /// </summary>
    public static IReadOnlyList<string> Warnings(LcmCache cache, CompoundRulePayload payload, Categories categories)
    {
        var warnings = new List<string>();
        foreach (var (side, category, features, memberFeatures) in new[]
                 {
                     ("left", categories.Left, categories.LeftFeatures, categories.LeftMemberFeatures),
                     ("right", categories.Right, categories.RightFeatures, categories.RightMemberFeatures),
                 })
        {
            if (!HasStem(cache, category, null))
                warnings.Add($"No entry has a stem analysis in the {side} category '{Label(category)}', so this rule has " +
                    $"nothing to join on the {side}; the parser cannot use it until one exists.");
            else if (features is { Count: > 0 } && !HasStem(cache, category, features))
                warnings.Add($"No stem in the {side} category '{Label(category)}' carries any of the exception features " +
                    $"{Names(features)}, so this rule has nothing to join on the {side}; tag a stem with one of them.");
            if (memberFeatures is { Count: > 0 })
            {
                var isEndoNonHead = payload.Kind == CompoundRulePayload.Endocentric &&
                    ((side == "left" && payload.HeadLast) || (side == "right" && !payload.HeadLast));
                warnings.Add(isEndoNonHead
                    ? $"The {side} member's inflection features are stored on its MSA (FieldWorks' HCLoader does not read them yet, " +
                      "LT-22942; PanGloss uses them to gate the rule and choose the non-head's stem name, divergence 142)."
                    : $"The {side} member is not an endocentric non-head, so PanGloss ignores its inflection features " +
                      "(reporting grammar.compound-rule.side-features-ignored) and FieldWorks' HCLoader does not read them yet (LT-22942).");
            }
        }
        return warnings;
    }

    /// <summary>Sentences for an existing rule whose member exception features no stem of the member category carries.</summary>
    public static IReadOnlyList<string> FeatureWarnings(LcmCache cache, IMoCompoundRule rule)
    {
        var warnings = new List<string>();
        if (rule is not IMoBinaryCompoundRule binary) return warnings;
        foreach (var (side, member) in new[] { ("left", binary.LeftMsaOA), ("right", binary.RightMsaOA) })
        {
            if (member?.PartOfSpeechRA is not { } category || member.ProdRestrictRC.Count == 0) continue;
            var features = member.ProdRestrictRC.ToList();
            if (!HasStem(cache, category, features))
                warnings.Add($"No stem in the {side} category '{Label(category)}' carries any of the exception features " +
                    $"{Names(features)}, so this rule has nothing to join on the {side}; tag a stem with one of them.");
        }
        return warnings;
    }

    private static bool HasStem(LcmCache cache, IPartOfSpeech category, IReadOnlyList<ICmPossibility>? anyOf)
    {
        var wanted = new HashSet<Guid> { category.Guid };
        foreach (var sub in category.ReallyReallyAllPossibilities) wanted.Add(sub.Guid);
        var needed = anyOf?.Select(feature => feature.Guid).ToHashSet();
        return cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Any(msa => msa.Owner is ILexEntry && msa.PartOfSpeechRA is { } pos && wanted.Contains(pos.Guid) &&
                (needed is null || msa.ProdRestrictRC.Any(feature => needed.Contains(feature.Guid))));
    }

    /// <summary>Resolves a member category, refusing an id that is not a part of speech in the project.</summary>
    internal static IPartOfSpeech ResolveCategory(LcmCache cache, CanonicalId id, string role) => Resolve(cache, id, role);

    private static IPartOfSpeech Resolve(LcmCache cache, CanonicalId id, string role)
    {
        try
        {
            return ReferenceFieldLowering.Resolve<IPartOfSpeech>(cache, id, CompoundRuleCreateOperationKinds.Create);
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new CompoundRuleRefusal(RefusalCodes.CompoundRuleInvalidCategory,
                $"The {role} category '{id.Value}' is not a category (part of speech) in the project.");
        }
    }

    private static bool Same(IMoCompoundRule existing, CompoundRulePayload payload, Categories categories)
    {
        if (existing is not IMoBinaryCompoundRule binary) return false;
        if (binary.LeftMsaOA?.PartOfSpeechRA?.Guid != categories.Left.Guid ||
            binary.RightMsaOA?.PartOfSpeechRA?.Guid != categories.Right.Guid) return false;
        if (!SameSet(binary.LeftMsaOA.ProdRestrictRC, categories.LeftFeatures) ||
            !SameSet(binary.RightMsaOA.ProdRestrictRC, categories.RightFeatures)) return false;
        if (!SameMemberFeatures(binary.LeftMsaOA.MsFeaturesOA, categories.LeftMemberFeatures) ||
            !SameMemberFeatures(binary.RightMsaOA.MsFeaturesOA, categories.RightMemberFeatures)) return false;
        switch (existing)
        {
            case IMoEndoCompound endo when payload.Kind == CompoundRulePayload.Endocentric:
            {
                // Compare the resulting category: an override equal to the head is no override.
                var head = payload.HeadLast ? categories.Right : categories.Left;
                var existingHead = endo.HeadLast ? binary.RightMsaOA?.PartOfSpeechRA : binary.LeftMsaOA?.PartOfSpeechRA;
                var existingResult = endo.OverridingMsaOA?.PartOfSpeechRA ?? existingHead;
                return endo.HeadLast == payload.HeadLast && existingResult?.Guid == (categories.Result ?? head).Guid &&
                    endo.OverridingMsaOA?.InflectionClassRA?.Guid == categories.ResultClass?.Guid;
            }
            case IMoExoCompound exo when payload.Kind == CompoundRulePayload.Exocentric:
                return exo.ToMsaOA?.PartOfSpeechRA?.Guid == categories.Result?.Guid &&
                    exo.ToMsaOA?.InflectionClassRA?.Guid == categories.ResultClass?.Guid;
            default:
                return false;
        }
    }

    private static bool SameSet(IEnumerable<ICmPossibility> existing, IReadOnlyList<ICmPossibility>? wanted) =>
        existing.Select(item => item.Guid).ToHashSet().SetEquals((wanted ?? []).Select(item => item.Guid));

    private static bool SameMemberFeatures(IFsFeatStruc? existing,
        IReadOnlyList<(IFsClosedFeature Feature, IFsSymFeatVal Value)>? wanted)
    {
        var wantedPairs = (wanted ?? []).Select(item => (item.Feature.Guid, item.Value.Guid)).ToHashSet();
        if (existing is null || existing.FeatureSpecsOC.Count == 0) return wantedPairs.Count == 0;
        var existingPairs = new HashSet<(Guid, Guid)>();
        foreach (var spec in existing.FeatureSpecsOC)
        {
            if (spec is not IFsClosedValue closed || closed.FeatureRA is null || closed.ValueRA is null) return false;
            existingPairs.Add((closed.FeatureRA.Guid, closed.ValueRA.Guid));
        }
        return existingPairs.SetEquals(wantedPairs);
    }

    private static string Label(IPartOfSpeech category) => Label((ICmObject)category);

    private static string Label(IFsFeatDefn feature) =>
        feature.Name.BestAnalysisAlternative?.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(feature.Guid).Value;

    private static string Label(IFsSymFeatVal value) =>
        value.Name.BestAnalysisAlternative?.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(value.Guid).Value;

    private static IReadOnlyList<(IFsClosedFeature Feature, IFsSymFeatVal Value)>? ResolveMemberFeatures(
        LcmCache cache, IReadOnlyList<InflectionFeatureChoice>? choices)
    {
        if (choices is null) return null;
        var validated = VariantTypeAuthoring.ValidateFeatures(cache, choices, CompoundRuleCreateOperationKinds.Create);
        var repository = cache.ServiceLocator.ObjectRepository;
        return validated.Select(choice => (
            (IFsClosedFeature)repository.GetObject(choice.Feature.ToGuid()),
            (IFsSymFeatVal)repository.GetObject(choice.Value.ToGuid()))).ToArray();
    }

    private static string Label(IMoInflClass inflectionClass) =>
        inflectionClass.Name.BestAnalysisAlternative?.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(inflectionClass.Guid).Value;

    /// <summary>Resolves exception features, each a member of the project's Exception Features list.</summary>
    internal static IReadOnlyList<ICmPossibility>? ResolveFeatures(LcmCache cache, IReadOnlyList<CanonicalId>? ids, string side)
    {
        if (ids is null) return null;
        var allowed = cache.LangProject.MorphologicalDataOA.ProdRestrictOA?.ReallyReallyAllPossibilities
            .ToDictionary(item => item.Guid) ?? [];
        return ids.Select(id => allowed.TryGetValue(id.ToGuid(), out var feature) ? feature
            : throw new CompoundRuleRefusal(RefusalCodes.CompoundRuleInvalidExceptionFeature,
                $"The {side} exception feature '{id.Value}' is not in the project's Exception Features list.")).ToArray();
    }

    /// <summary>Resolves the class, which must belong to the output category or an ancestor of it.</summary>
    internal static IMoInflClass ResolveClass(LcmCache cache, CanonicalId id, IPartOfSpeech outputCategory)
    {
        IMoInflClass inflectionClass;
        try
        {
            inflectionClass = ReferenceFieldLowering.Resolve<IMoInflClass>(cache, id, CompoundRuleCreateOperationKinds.Create);
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new CompoundRuleRefusal(RefusalCodes.CompoundRuleInvalidInflectionClass,
                $"The inflection class '{id.Value}' is not an inflection class in the project.");
        }
        var owner = LexicalFormAuthoring.OwningCategory(inflectionClass);
        if (!LexicalFormAuthoring.InCategoryOrAncestor(owner, outputCategory))
            throw new CompoundRuleRefusal(RefusalCodes.CompoundRuleInvalidInflectionClass,
                $"The inflection class '{id.Value}' does not belong to '{Label(outputCategory)}', the category the compound " +
                "has, or one of its ancestors.");
        return inflectionClass;
    }
}

internal sealed class CompoundRuleRefusal : ProposalRefusalException
{
    internal CompoundRuleRefusal(string code, string message)
        : base(code, FailureReason.Refused, message, new Dictionary<string, string>()) { }
}

internal sealed class CompoundRuleCreateHandler : IOperationHandler
{
    internal static readonly CompoundRuleCreateHandler Instance = new();
    private const string Kind = CompoundRuleCreateOperationKinds.Create;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        if (operation.Placement is not null)
            throw new InvalidOperationException($"'{Kind}': a compound rule is appended after the existing rules; placement is not defined.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var payload = CompoundRulePayload.Parse(OperationSlotRegistry.After(operation), Kind);
        var (id, data) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        CreateIdentity.RequireFresh(cache, entityId, Kind,
            payload.Kind == CompoundRulePayload.Endocentric ? "MoEndoCompound" : "MoExoCompound");
        var categories = CompoundRule.Check(cache, payload);
        var before = Read(data, entityId);
        touchedTargets.Add(id);
        CompoundRule.Create(cache, data, entityId.ToGuid(), payload, categories);
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataCompoundRules, before, Read(data, entityId),
            Preview(payload, categories, CompoundRule.Warnings(cache, payload, categories)));
    }

    /// <summary>Reads only whether the rule's identity exists: the named categories may be created by earlier
    /// operations of the same Proposal, so they cannot be resolved before it runs.</summary>
    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        CompoundRulePayload.Parse(OperationSlotRegistry.After(operation), Kind);
        var (id, data) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        var current = Read(data, entityId);
        if (!data.CompoundRulesOS.Any(item => item.Guid == entityId.ToGuid()))
            CreateIdentity.AddCollision(cache, entityId, null, current);
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataCompoundRules, current, current);
    }

    private static JsonElement Preview(CompoundRulePayload payload, CompoundRule.Categories categories, IReadOnlyList<string> warnings) =>
        JsonSerializer.SerializeToElement(new
        {
            compounds = CompoundRule.Describe(payload, categories),
            warnings = warnings.Count == 0 ? null : warnings,
            kind = payload.Kind,
            headLast = payload.Kind == CompoundRulePayload.Endocentric ? payload.HeadLast : (bool?)null,
            left = payload.Left.Value,
            right = payload.Right.Value,
            result = payload.Result?.Value,
            leftExceptionFeatures = payload.LeftExceptionFeatures?.Select(id => id.Value).ToArray(),
            rightExceptionFeatures = payload.RightExceptionFeatures?.Select(id => id.Value).ToArray(),
            leftFeatures = payload.LeftMemberFeatures?.Select(choice => new { feature = choice.Feature.Value, value = choice.Value.Value }).ToArray(),
            rightFeatures = payload.RightMemberFeatures?.Select(choice => new { feature = choice.Feature.Value, value = choice.Value.Value }).ToArray(),
            resultInflectionClass = payload.ResultInflectionClass?.Value,
        }, OmitNull);

    private static readonly JsonSerializerOptions OmitNull = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static Dictionary<string, string> Read(IMoMorphData data, CanonicalId entityId)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var rules = data.CompoundRulesOS;
        for (var i = 0; i < rules.Count; i++)
            result[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = CanonicalId.FromGuid(rules[i].Guid).Value;
        return result;
    }
}
