using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Checks whether a <c>simultaneous</c> regular rewrite rule has a multi-token focus whose sites can share a
/// segment and trigger <c>construct.overlapping-simultaneous-multi-token-focus</c>, pinned by <c>SimultaneousFocusOverlapTests</c>.
/// </summary>
public static class SimultaneousFocusOverlap
{
    private const string DottedCircle = "\u25CC";

    private abstract record FocusNode;
    private sealed record PhonemeNode(IPhPhoneme Phoneme) : FocusNode;
    private sealed record NaturalClassNode(IPhNaturalClass NaturalClass, IReadOnlySet<Guid> VariableFeatures) : FocusNode;
    private sealed record BoundaryNode : FocusNode;
    private sealed record UnknownNode : FocusNode;

    /// <summary>Returns the compose warning message for <paramref name="intent"/>, or null when the screen admits it.</summary>
    public static string? WarningFor(LcmCache cache, AuthorPhonologicalRuleIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        return ScreenRefuses(cache, intent)
            ? ComposeWarningMessage(intent.Name, intent.Input.Count, intent)
            : null;
    }

    /// <summary>Returns the compose warning message for the post-edit state of <paramref name="edit"/>, or null when it does not overlap.</summary>
    public static string? WarningFor(LcmCache cache, EditPhonologicalRuleIntent edit)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(edit);
        var ruleId = LexicalFormAuthoring.Normalize(edit.Rule);
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(ruleId.ToGuid(), out var found) ||
            found is not IPhRegularRule regular ||
            PhonologicalRuleReader.Read(regular) is not { } current)
            return null;
        var change = edit.Change;
        var outcomes = change.RightHandSides
            ?? (change.Output is not null || change.Left is not null || change.Right is not null
                ? current.Outcomes.Select((o, i) => i == 0 ? o with
                {
                    Output = change.Output ?? o.Output,
                    Left = change.Left ?? o.Left,
                    Right = change.Right ?? o.Right,
                } : o).ToArray()
                : current.Outcomes);
        var resulting = new AuthorPhonologicalRuleIntent(
            change.Name ?? current.Name,
            change.Direction ?? current.Direction,
            change.Input ?? current.Input,
            [], [], [], RightHandSides: outcomes);
        return ScreenRefuses(cache, resulting, excludeRuleGuid: regular.Guid)
            ? ComposeWarningMessage(resulting.Name, resulting.Input.Count, resulting)
            : null;
    }

    /// <summary>Returns whether <paramref name="intent"/> triggers <c>construct.overlapping-simultaneous-multi-token-focus</c>, pinned by <c>SimultaneousFocusOverlapTests</c>.</summary>
    public static bool ScreenRefuses(LcmCache cache, AuthorPhonologicalRuleIntent intent, Guid? excludeRuleGuid = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        return FocusMaySelfOverlap(cache, intent, excludeRuleGuid) && !IsSameLengthSimultaneousShape(cache, intent);
    }

    /// <summary>Returns whether <paramref name="rule"/> triggers <c>construct.overlapping-simultaneous-multi-token-focus</c>, pinned by <c>SimultaneousFocusOverlapTests</c>.</summary>
    public static bool ScreenRefuses(LcmCache cache, IPhRegularRule rule)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(rule);
        return FocusMaySelfOverlap(cache, rule) && !IsSameLengthSimultaneousShape(rule);
    }

    private static bool IsSameLengthSimultaneousShape(LcmCache cache, AuthorPhonologicalRuleIntent intent)
    {
        if (intent.Direction != PhonologicalRuleDirection.Simultaneous ||
            intent.Input.Count < 2 ||
            intent.Outcomes.Count == 0)
            return false;
        var repository = cache.ServiceLocator.ObjectRepository;
        if (!intent.Input.All(item => IsSimpleIntentItem(repository, item))) return false;
        return intent.Outcomes.All(outcome =>
            outcome.Output.Count == intent.Input.Count &&
            outcome.Output.All(item => IsSimpleIntentItem(repository, item)));
    }

    private static bool IsSimpleIntentItem(ICmObjectRepository repository, PhonologicalRuleItem item)
    {
        if (item.Change is { Count: > 0 }) return true;
        if (item.Phoneme is { } phonemeId &&
            repository.TryGetObject(LexicalFormAuthoring.Normalize(phonemeId).ToGuid(), out var foundPhoneme) &&
            foundPhoneme is IPhPhoneme)
            return true;
        if (item.NaturalClass is { } classId &&
            repository.TryGetObject(LexicalFormAuthoring.Normalize(classId).ToGuid(), out var foundClass) &&
            foundClass is IPhNaturalClass)
            return true;
        return false;
    }

    private static bool IsSameLengthSimultaneousShape(IPhRegularRule rule)
    {
        if (rule.Disabled || rule.Direction != 2 || rule.StrucDescOS.Count < 2 || rule.RightHandSidesOS.Count == 0)
            return false;
        if (!rule.StrucDescOS.All(IsSimpleContext)) return false;
        foreach (var rhs in rule.RightHandSidesOS)
            if (rhs.StrucChangeOS.Count != rule.StrucDescOS.Count || !rhs.StrucChangeOS.All(IsSimpleContext))
                return false;
        return rule.StrucDescOS.Any(context => context is IPhSimpleContextBdry) ||
            !rule.RightHandSidesOS.Any(rhs => rhs.StrucChangeOS.Any(context => context is IPhSimpleContextBdry));
    }

    private static bool IsSimpleContext(IPhPhonContext context) => context switch
    {
        IPhSimpleContextSeg { FeatureStructureRA: not null } => true,
        IPhSimpleContextNC { FeatureStructureRA: not null } => true,
        IPhSimpleContextBdry { FeatureStructureRA: not null } => true,
        _ => false,
    };

    /// <summary>Returns whether <paramref name="intent"/> has a <c>simultaneous</c> multi-token focus whose sites may overlap.</summary>
    public static bool FocusMaySelfOverlap(LcmCache cache, AuthorPhonologicalRuleIntent intent, Guid? excludeRuleGuid = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.Direction != PhonologicalRuleDirection.Simultaneous || intent.Input.Count < 2) return false;
        var repository = cache.ServiceLocator.ObjectRepository;
        var nodes = intent.Input.Select(item => ResolveItem(repository, item)).ToArray();
        return FocusMaySelfOverlap(cache, nodes, intent.Outcomes, excludeRuleGuid);
    }

    /// <summary>Returns whether an active <paramref name="rule"/> has a <c>simultaneous</c> multi-token focus whose sites may overlap.</summary>
    public static bool FocusMaySelfOverlap(LcmCache cache, IPhRegularRule rule)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.Disabled || rule.Direction != 2 || rule.StrucDescOS.Count < 2) return false;
        var nodes = rule.StrucDescOS.Select(ResolveContext).ToArray();
        return FocusMaySelfOverlap(cache, nodes, overrideOutcomes: null, excludeRuleGuid: null);
    }

    /// <summary>Builds the non-refusing compose advisory message for an overlapping simultaneous multi-token focus.</summary>
    public static string ComposeWarningMessage(string? ruleName, int focusLength, AuthorPhonologicalRuleIntent? intent = null)
    {
        var label = string.IsNullOrWhiteSpace(ruleName) ? "(unnamed rule)" : ruleName;
        var anchoredNote = intent is not null && HasBoundaryOrContext(intent)
            ? " Because this rule is conditioned by a context or boundary, switching direction to 'left-to-right' (or 'right-to-left') often gives the same result."
            : " If simultaneous self-overlap is not needed, switching direction to 'left-to-right' (or 'right-to-left') avoids the refusal.";
        return $"Rule '{label}' uses direction 'simultaneous' with a {focusLength}-token focus whose sites may overlap " +
            "and whose output changes length or introduces a boundary on an all-segment focus. " +
            "FieldWorks and HermitCrab support it, so keep 'simultaneous' if overlapping self-feeding on the unchanged string is intended; " +
            "however, PanGloss's Affected Set screen cannot compile it (construct.overlapping-simultaneous-multi-token-focus), so Trials will fall back to whole-corpus parsing." +
            anchoredNote;
    }

    private static bool HasBoundaryOrContext(AuthorPhonologicalRuleIntent intent) =>
        intent.Outcomes.Any(outcome => outcome.Left.Count > 0 || outcome.Right.Count > 0);

    private static FocusNode ResolveItem(ICmObjectRepository repository, PhonologicalRuleItem item)
    {
        if (item.Phoneme is { } phonemeId &&
            repository.TryGetObject(LexicalFormAuthoring.Normalize(phonemeId).ToGuid(), out var foundPhoneme) &&
            foundPhoneme is IPhPhoneme phoneme)
            return new PhonemeNode(phoneme);
        if (item.NaturalClass is { } classId &&
            repository.TryGetObject(LexicalFormAuthoring.Normalize(classId).ToGuid(), out var foundClass) &&
            foundClass is IPhNaturalClass naturalClass)
        {
            var vars = (item.Variables ?? [])
                .Select(variable => LexicalFormAuthoring.Normalize(variable.Feature).ToGuid())
                .ToHashSet();
            return new NaturalClassNode(naturalClass, vars);
        }
        return new UnknownNode();
    }

    private static FocusNode ResolveContext(IPhPhonContext context) => context switch
    {
        IPhSimpleContextSeg { FeatureStructureRA: { } phoneme } => new PhonemeNode(phoneme),
        IPhSimpleContextNC { FeatureStructureRA: { } naturalClass } nc => new NaturalClassNode(naturalClass,
            nc.PlusConstrRS.Concat(nc.MinusConstrRS)
                .Select(constraint => constraint.FeatureRA?.Guid)
                .OfType<Guid>()
                .ToHashSet()),
        IPhSimpleContextBdry => new BoundaryNode(),
        _ => new UnknownNode(),
    };

    private static bool FocusMaySelfOverlap(LcmCache cache, IReadOnlyList<FocusNode> nodes,
        IReadOnlyList<PhonologicalRuleOutcome>? overrideOutcomes, Guid? excludeRuleGuid)
    {
        var phonData = cache.LangProject.PhonologicalDataOA;
        var closedFeatures = cache.LangProject.PhFeatureSystemOA?.FeaturesOC.OfType<IFsClosedFeature>().ToArray() ?? [];
        var matcher = closedFeatures.Length == 0
            ? CreateSpellingMatcher()
            : CreateFeatureMatcher(cache, phonData, closedFeatures, nodes.Count, overrideOutcomes, excludeRuleGuid);
        for (var shift = 1; shift < nodes.Count; shift++)
        {
            var overlaps = true;
            for (var index = 0; index < nodes.Count - shift; index++)
            {
                if (!matcher(nodes[index], nodes[index + shift]))
                {
                    overlaps = false;
                    break;
                }
            }
            if (overlaps) return true;
        }
        return false;
    }

    private static Func<FocusNode, FocusNode, bool> CreateSpellingMatcher() => (a, b) =>
    {
        if (a is UnknownNode || b is UnknownNode) return true;
        if (a is BoundaryNode || b is BoundaryNode) return a is BoundaryNode && b is BoundaryNode;
        var spellingsA = NodeSpellings(a);
        var spellingsB = NodeSpellings(b);
        if (spellingsA is null || spellingsB is null) return true;
        return spellingsA.Overlaps(spellingsB);
    };

    private static HashSet<string>? NodeSpellings(FocusNode node) => node switch
    {
        PhonemeNode p => PhonemeSpellings(p.Phoneme),
        NaturalClassNode { NaturalClass: IPhNCSegments segs } => segs.SegmentsRC.SelectMany(PhonemeSpellings)
            .ToHashSet(StringComparer.Ordinal),
        _ => null,
    };

    private static HashSet<string> PhonemeSpellings(IPhPhoneme phoneme) => phoneme.CodesOS
        .SelectMany(code => code.Representation.AvailableWritingSystemIds
            .Select(ws => code.Representation.get_String(ws)?.Text).OfType<string>())
        .Select(text => text.Replace(DottedCircle, string.Empty).Normalize(NormalizationForm.FormD))
        .Where(text => text.Length > 0)
        .ToHashSet(StringComparer.Ordinal);

    private static Func<FocusNode, FocusNode, bool> CreateFeatureMatcher(
        LcmCache cache, IPhPhonData? phonData, IFsClosedFeature[] closedFeatures,
        int overrideInputCount, IReadOnlyList<PhonologicalRuleOutcome>? overrideOutcomes, Guid? excludeRuleGuid)
    {
        var allValues = closedFeatures.ToDictionary(
            feature => feature.Guid,
            feature => feature.ValuesOC.Select(value => value.Guid).ToHashSet());
        var phonemes = phonData?.PhonemeSetsOS.FirstOrDefault()?.PhonemesOC.ToArray() ?? [];
        var createdUnset = CreatedUnsetFeatures(cache, phonData, closedFeatures, allValues,
            overrideInputCount, overrideOutcomes, excludeRuleGuid);
        var unconstrained = new HashSet<Guid>(createdUnset);
        foreach (var feature in closedFeatures)
        {
            var full = allValues[feature.Guid];
            if (phonemes.Any(phoneme => PhonemeLane(phoneme, feature.Guid, full).SetEquals(full)))
                unconstrained.Add(feature.Guid);
        }

        return (a, b) =>
        {
            if (a is UnknownNode || b is UnknownNode) return true;
            if (a is BoundaryNode || b is BoundaryNode) return a is BoundaryNode && b is BoundaryNode;
            foreach (var feature in closedFeatures)
            {
                if (unconstrained.Contains(feature.Guid)) continue;
                var full = allValues[feature.Guid];
                var laneA = NodeLane(a, feature.Guid, full);
                var laneB = NodeLane(b, feature.Guid, full);
                if (laneA.Count == 0 || laneB.Count == 0 || laneA.Overlaps(laneB)) continue;
                return false;
            }
            return true;
        };
    }

    private static HashSet<Guid> CreatedUnsetFeatures(
        LcmCache cache, IPhPhonData? phonData, IFsClosedFeature[] closedFeatures,
        IReadOnlyDictionary<Guid, HashSet<Guid>> allValues,
        int overrideInputCount, IReadOnlyList<PhonologicalRuleOutcome>? overrideOutcomes, Guid? excludeRuleGuid)
    {
        var created = new HashSet<Guid>();
        void MarkNaturalClass(IPhNaturalClass naturalClass, IReadOnlySet<Guid> variableFeatures)
        {
            var node = new NaturalClassNode(naturalClass, variableFeatures);
            foreach (var feature in closedFeatures)
            {
                var full = allValues[feature.Guid];
                if (NodeLane(node, feature.Guid, full).SetEquals(full)) created.Add(feature.Guid);
            }
        }

        foreach (var rule in phonData?.PhonRulesOS.OfType<IPhRegularRule>() ?? [])
        {
            if (rule.Disabled || rule.Guid == excludeRuleGuid) continue;
            foreach (var rhs in rule.RightHandSidesOS)
            {
                if (rhs.StrucChangeOS.Count == rule.StrucDescOS.Count) continue;
                foreach (var context in rhs.StrucChangeOS.OfType<IPhSimpleContextNC>())
                    if (context.FeatureStructureRA is { } naturalClass)
                        MarkNaturalClass(naturalClass, VariableFeatures(context));
            }
        }

        if (overrideOutcomes is not null)
        {
            var repository = cache.ServiceLocator.ObjectRepository;
            foreach (var outcome in overrideOutcomes)
            {
                if (outcome.Output.Count == overrideInputCount) continue;
                foreach (var item in outcome.Output)
                {
                    if (item.NaturalClass is not { } classId ||
                        !repository.TryGetObject(LexicalFormAuthoring.Normalize(classId).ToGuid(), out var found) ||
                        found is not IPhNaturalClass naturalClass) continue;
                    var vars = (item.Variables ?? [])
                        .Select(variable => LexicalFormAuthoring.Normalize(variable.Feature).ToGuid())
                        .ToHashSet();
                    MarkNaturalClass(naturalClass, vars);
                }
            }
        }

        foreach (var affixProcess in cache.ServiceLocator.GetInstance<IMoAffixProcessRepository>().AllInstances())
        {
            if (affixProcess.IsAbstract) continue;
            foreach (var insert in affixProcess.OutputOS.OfType<IMoInsertNC>())
                if (insert.ContentRA is { } naturalClass)
                    MarkNaturalClass(naturalClass, new HashSet<Guid>());
        }
        return created;
    }

    private static IReadOnlySet<Guid> VariableFeatures(IPhSimpleContextNC context) =>
        context.PlusConstrRS.Concat(context.MinusConstrRS)
            .Select(constraint => constraint.FeatureRA?.Guid)
            .OfType<Guid>()
            .ToHashSet();

    private static HashSet<Guid> NodeLane(FocusNode node, Guid featureGuid, HashSet<Guid> full) => node switch
    {
        PhonemeNode phoneme => PhonemeLane(phoneme.Phoneme, featureGuid, full),
        NaturalClassNode nc when nc.VariableFeatures.Contains(featureGuid) => full,
        NaturalClassNode { NaturalClass: IPhNCFeatures fc } => FeatureStructLane(fc.FeaturesOA, featureGuid, full),
        NaturalClassNode { NaturalClass: IPhNCSegments sc } => sc.SegmentsRC
            .SelectMany(segment => PhonemeLane(segment, featureGuid, full))
            .ToHashSet(),
        _ => full,
    };

    private static HashSet<Guid> PhonemeLane(IPhPhoneme phoneme, Guid featureGuid, HashSet<Guid> full) =>
        FeatureStructLane(phoneme.FeaturesOA, featureGuid, full);

    private static HashSet<Guid> FeatureStructLane(IFsFeatStruc? structure, Guid featureGuid, HashSet<Guid> full)
    {
        if (structure is null) return full;
        var values = structure.FeatureSpecsOC.OfType<IFsClosedValue>()
            .Where(spec => spec.FeatureRA?.Guid == featureGuid && spec.ValueRA is not null)
            .Select(spec => spec.ValueRA.Guid)
            .ToHashSet();
        return values.Count > 0 ? values : full;
    }
}
