using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// What still refers to a grammar or text object, for the delete composers and their handlers, so neither cascades.
/// Every refusal names each referrer with its class, id and the entry or rule that holds it.
/// </summary>
public static class UnusedObjects
{
    /// <summary>The objects that refer to <paramref name="value"/>, never itself nor anything it owns.</summary>
    public static IReadOnlyList<ICmObject> Referrers(ICmObject value) =>
        value.ReferringObjects.Where(user => !ReferenceEquals(user, value) && !IsOwnedBy(user, value))
            .OrderBy(user => user.ClassName, StringComparer.Ordinal).ThenBy(user => user.Guid).ToArray();

    /// <summary>Names an object as a class, an id and the entry or rule it belongs to.</summary>
    public static string Describe(ICmObject value)
    {
        var where = string.Empty;
        for (var current = value; current is not null; current = current.Owner)
        {
            if (current is ILexEntry entry) { where = $" of entry '{entry.HeadWord.Text}'"; break; }
            if (!ReferenceEquals(current, value) && current is IPhRegularRule or IPhMetathesisRule or IMoCompoundRule or IPhEnvironment)
            {
                where = $" of {current.ClassName} {current.Guid:D}";
                break;
            }
        }
        return $"a {value.ClassName} ({value.Guid:D}){where}";
    }

    private static void RequireNone(IReadOnlyList<ICmObject> users, string subject, string kind, string remedy)
    {
        if (users.Count == 0) return;
        throw new InvalidOperationException(
            $"'{kind}': {subject} is still used by {users.Count} object{(users.Count == 1 ? string.Empty : "s")}: " +
            string.Join("; ", users.Take(10).Select(Describe)) + (users.Count > 10 ? $"; and {users.Count - 10} more" : string.Empty) +
            $". {remedy}");
    }

    /// <summary>Requires an Exception Features item with no sub-items and no referrer.</summary>
    public static void RequireUnusedExceptionFeature(LcmCache cache, ICmPossibility feature, CanonicalId id, string kind)
    {
        var list = cache.LangProject.MorphologicalDataOA?.ProdRestrictOA;
        if (list is null || feature.OwningList?.Guid != list.Guid)
            throw new InvalidOperationException($"'{kind}': '{id.Value}' is not an item of the Exception Features list.");
        if (feature.SubPossibilitiesOS.Count > 0)
            throw new InvalidOperationException(
                $"'{kind}': exception feature '{id.Value}' has {feature.SubPossibilitiesOS.Count} sub-item(s) " +
                $"({string.Join(", ", feature.SubPossibilitiesOS.Take(5).Select(sub => sub.Guid.ToString("D")))}); delete those first.");
        RequireNone(FeatureReferrers(feature), $"exception feature '{id.Value}'", kind,
            "Remove the feature from each with compose-edit-exception-features first.");
    }

    /// <summary>
    /// The Phonological Rule Features wrappers (<c>PhPhonRuleFeat</c>) that name <paramref name="feature"/>. FieldWorks
    /// keeps one per feature a rule has used and removes it with the feature: LibLCM's <c>CmPossibilityList</c>
    /// <c>RemoveObjectSideEffectsInternal</c> calls <c>IPhPhonData.RemovePhonRuleFeat</c> when an item leaves the Exception
    /// Features list (<c>MoMorphData.ProdRestrict</c>).
    /// </summary>
    public static IReadOnlyList<IPhPhonRuleFeat> Wrappers(LcmCache cache, ICmPossibility feature) =>
        (cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA?.PossibilitiesOS ?? Enumerable.Empty<ICmPossibility>())
        .OfType<IPhPhonRuleFeat>().Where(wrapper => wrapper.ItemRA?.Guid == feature.Guid).ToArray();

    // A wrapper no rule branch holds goes with the feature; one a branch still holds is listed through its holders.
    private static IReadOnlyList<ICmObject> FeatureReferrers(ICmPossibility feature)
    {
        var cache = feature.Cache;
        var wrappers = Wrappers(cache, feature).Select(wrapper => wrapper.Guid).ToHashSet();
        var result = new List<ICmObject>();
        foreach (var user in Referrers(feature))
            if (user is IPhPhonRuleFeat wrapper && wrappers.Contains(wrapper.Guid)) result.AddRange(Referrers(wrapper));
            else result.Add(user);
        return result.OrderBy(user => user.ClassName, StringComparer.Ordinal).ThenBy(user => user.Guid).ToArray();
    }

    /// <summary>Requires an environment of the phonological data that nothing refers to.</summary>
    public static void RequireUnusedEnvironment(IPhEnvironment environment, CanonicalId id, string kind)
    {
        if (environment.Owner is not IPhPhonData)
            throw new InvalidOperationException($"'{kind}': '{id.Value}' is not an environment of the phonological data.");
        RequireNone(Referrers(environment), $"environment '{id.Value}'", kind,
            "Take the environment off each of them first.");
    }

    /// <summary>The natural-class names an environment string writes between square brackets.</summary>
    public static IEnumerable<string> BracketedNames(string? representation) =>
        string.IsNullOrEmpty(representation) ? [] :
            Regex.Matches(representation, @"\[([^\[\]]+)\]").Select(match => match.Groups[1].Value.Trim());

    public static IEnumerable<string> Labels(IPhNaturalClass naturalClass)
    {
        foreach (var field in new IMultiAccessorBase[] { naturalClass.Name, naturalClass.Abbreviation })
            foreach (var ws in field.AvailableWritingSystemIds)
                if (field.get_String(ws).Text is { Length: > 0 } text) yield return text.Trim();
    }

    /// <summary>Requires a natural class no rule, class or environment (object or string) uses.</summary>
    public static void RequireUnusedNaturalClass(LcmCache cache, IPhNaturalClass naturalClass, CanonicalId id, string kind)
    {
        if (naturalClass.Owner is not IPhPhonData data)
            throw new InvalidOperationException($"'{kind}': '{id.Value}' is not a natural class of the phonological data.");
        var users = Referrers(naturalClass).ToList();
        var labels = Labels(naturalClass).ToHashSet(StringComparer.Ordinal);
        foreach (var environment in data.EnvironmentsOS)
            if (!users.Contains(environment) &&
                BracketedNames(environment.StringRepresentation?.Text).Any(labels.Contains))
                users.Add(environment);
        RequireNone(users, $"natural class '{id.Value}'", kind,
            "Remove the class from each (environments by editing their string) or relink with compose-relink-natural-class first.");
    }

    /// <summary>
    /// Requires an inflection class with no subclass and no referrer: no stem or affix MSA, affix allomorph, derivational
    /// from/to slot or category default points at it.
    /// </summary>
    public static void RequireUnusedInflectionClass(IMoInflClass inflectionClass, CanonicalId id, string kind)
    {
        if (inflectionClass.Owner is not (IPartOfSpeech or IMoInflClass))
            throw new InvalidOperationException($"'{kind}': '{id.Value}' is not an inflection class of a category.");
        if (inflectionClass.SubclassesOC.Count > 0)
            throw new InvalidOperationException(
                $"'{kind}': inflection class '{id.Value}' has {inflectionClass.SubclassesOC.Count} subclass(es) " +
                $"({string.Join(", ", inflectionClass.SubclassesOC.Take(5).Select(sub => sub.Guid.ToString("D")))}); delete those first.");
        RequireNone(Referrers(inflectionClass), $"inflection class '{id.Value}'", kind,
            "Remove the class from each first (compose-edit-affix-inflection-classes, compose-edit-stem-inflection-class, " +
            "compose-edit-part-of-speech-inflection-class-default).");
    }

    /// <summary>Requires a Note that a Segment owns.</summary>
    public static void RequireSegmentNote(INote note, CanonicalId id, string kind)
    {
        if (note.Owner is not ISegment)
            throw new InvalidOperationException($"'{kind}': '{id.Value}' is not a Note of a Text Segment.");
    }

    /// <summary>
    /// Requires a closed feature of the morphosyntactic feature system that nothing refers to, including any reference
    /// to one of its symbolic values (from MSAs, allomorphs, template slots, stem names, inflection classes, or categories).
    /// </summary>
    public static void RequireUnusedInflectionFeature(LcmCache cache, IFsClosedFeature feature, CanonicalId id, string kind)
    {
        var system = cache.LangProject.MsFeatureSystemOA;
        if (system is null || feature.Owner?.Guid != system.Guid || !system.FeaturesOC.Contains(feature))
            throw new InvalidOperationException(
                $"'{kind}': '{id.Value}' is not a closed feature of the morphosyntactic feature system.");
        var users = FeatureAndValueReferrers(feature);
        if (users.Count == 0) return;
        throw new InvalidOperationException(
            $"'{kind}': inflection feature '{id.Value}' is still used by {users.Count} object{(users.Count == 1 ? string.Empty : "s")}: " +
            string.Join("; ", users.Take(10).Select(DescribeFeatureUser)) +
            (users.Count > 10 ? $"; and {users.Count - 10} more" : string.Empty) +
            ". Remove the feature and its values from each referencing MSA, allomorph, template slot, stem name, inflection class, or category first.");
    }

    /// <summary>
    /// Requires a symbolic value of a closed feature in the morphosyntactic feature system that nothing refers to and
    /// that is not the feature's last remaining value.
    /// </summary>
    public static void RequireUnusedInflectionFeatureValue(LcmCache cache, IFsSymFeatVal value, CanonicalId id, string kind)
    {
        var system = cache.LangProject.MsFeatureSystemOA;
        if (value.Owner is not IFsClosedFeature feature || system is null ||
            feature.Owner?.Guid != system.Guid || !system.FeaturesOC.Contains(feature) || !feature.ValuesOC.Contains(value))
            throw new InvalidOperationException(
                $"'{kind}': '{id.Value}' is not a value of a closed feature in the morphosyntactic feature system.");
        var users = Referrers(value);
        if (users.Count > 0)
            throw new InvalidOperationException(
                $"'{kind}': inflection feature value '{id.Value}' is still used by {users.Count} object{(users.Count == 1 ? string.Empty : "s")}: " +
                string.Join("; ", users.Take(10).Select(DescribeFeatureUser)) +
                (users.Count > 10 ? $"; and {users.Count - 10} more" : string.Empty) +
                ". Remove the value from each referencing MSA, allomorph, template slot, stem name, inflection class, or category first.");
        if (feature.ValuesOC.Count <= 1)
            throw new InvalidOperationException(
                $"'{kind}': inflection feature value '{id.Value}' is the last value of its feature; delete the feature with compose-delete-inflection-feature instead.");
    }

    /// <summary>
    /// Requires a closed feature of the phonological feature system that nothing refers to, including any reference
    /// to one of its symbolic values (from phonemes, natural classes, phonological rules, or environments).
    /// </summary>
    public static void RequireUnusedPhonologicalFeature(LcmCache cache, IFsClosedFeature feature, CanonicalId id, string kind)
    {
        var system = cache.LangProject.PhFeatureSystemOA;
        if (system is null || feature.Owner?.Guid != system.Guid || !system.FeaturesOC.Contains(feature))
            throw new InvalidOperationException(
                $"'{kind}': '{id.Value}' is not a closed feature of the phonological feature system.");
        var users = PhonologicalFeatureReferrers(feature);
        if (users.Count == 0) return;
        throw new InvalidOperationException(
            $"'{kind}': phonological feature '{id.Value}' is still used by {users.Count} object{(users.Count == 1 ? string.Empty : "s")}: " +
            string.Join("; ", users.Take(10).Select(DescribePhonologicalFeatureUser)) +
            (users.Count > 10 ? $"; and {users.Count - 10} more" : string.Empty) +
            ". Remove the feature and its values from each referencing phoneme, natural class, phonological rule, or environment first.");
    }

    private static IReadOnlyList<ICmObject> FeatureAndValueReferrers(IFsClosedFeature feature)
    {
        var users = new Dictionary<Guid, ICmObject>();
        foreach (var user in Referrers(feature))
            users.TryAdd(user.Guid, user);
        foreach (var value in feature.ValuesOC)
            foreach (var user in Referrers(value))
                users.TryAdd(user.Guid, user);
        return users.Values.OrderBy(user => user.ClassName, StringComparer.Ordinal)
            .ThenBy(user => user.Guid).ToArray();
    }

    // Follow PhFeatureConstraint to its holders; report the constraint itself when orphaned.
    private static IReadOnlyList<ICmObject> PhonologicalFeatureReferrers(IFsClosedFeature feature)
    {
        var users = new Dictionary<Guid, ICmObject>();
        foreach (var user in FeatureAndValueReferrers(feature))
        {
            if (user is IPhFeatureConstraint constraint)
            {
                var holders = Referrers(constraint);
                if (holders.Count > 0)
                    foreach (var holder in holders) users.TryAdd(holder.Guid, holder);
                else
                    users.TryAdd(constraint.Guid, constraint);
            }
            else
            {
                users.TryAdd(user.Guid, user);
            }
        }
        return users.Values.OrderBy(user => user.ClassName, StringComparer.Ordinal)
            .ThenBy(user => user.Guid).ToArray();
    }

    private static string DescribePhonologicalFeatureUser(ICmObject value)
    {
        var parts = new List<string>();
        for (var current = value; current is not null; current = current.Owner)
        {
            if (!ReferenceEquals(current, value) && current is
                IPhPhoneme or IPhNaturalClass or IPhRegularRule or IPhMetathesisRule or IPhEnvironment)
            {
                var label = PhonologicalHolderLabel(current);
                parts.Add(label is null
                    ? $"{current.ClassName} ({current.Guid:D})"
                    : $"{current.ClassName} '{label}' ({current.Guid:D})");
            }
        }
        var selfLabel = value is IPhPhoneme or IPhNaturalClass or IPhRegularRule or IPhMetathesisRule or IPhEnvironment
            ? PhonologicalHolderLabel(value) : null;
        var head = selfLabel is null
            ? $"a {value.ClassName} ({value.Guid:D})"
            : $"a {value.ClassName} '{selfLabel}' ({value.Guid:D})";
        return parts.Count == 0 ? head : $"{head} of {string.Join(" of ", parts)}";
    }

    private static string? PhonologicalHolderLabel(ICmObject item)
    {
        var name = item switch
        {
            IPhPhoneme phoneme => phoneme.Name.BestAnalysisAlternative.Text is { Length: > 0 } n && n != "***"
                ? n
                : phoneme.CodesOS.FirstOrDefault()?.Representation.BestVernacularAlternative.Text,
            IPhNaturalClass naturalClass => naturalClass.Name.BestAnalysisAlternative.Text,
            IPhRegularRule rule => rule.Name.BestAnalysisAlternative.Text,
            IPhMetathesisRule metathesis => metathesis.Name.BestAnalysisAlternative.Text,
            IPhEnvironment environment => environment.StringRepresentation?.Text is { Length: > 0 } s
                ? s
                : environment.Name.BestAnalysisAlternative.Text,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(name) || name == "***" ? null : name;
    }

    private static string DescribeFeatureUser(ICmObject value)
    {
        var parts = new List<string>();
        for (var current = value; current is not null; current = current.Owner)
        {
            if (current is ILexEntry entry)
            {
                parts.Add($"entry '{entry.HeadWord.Text}'");
                break;
            }
            if (!ReferenceEquals(current, value) && current is
                IMoStemMsa or IMoInflAffMsa or IMoDerivAffMsa or
                IMoAffixAllomorph or IMoStemAllomorph or
                IMoInflAffixSlot or IMoStemName or IMoInflClass or
                IPartOfSpeech or ILexEntryInflType)
            {
                var label = FeatureHolderLabel(current);
                parts.Add(label is null
                    ? $"{current.ClassName} ({current.Guid:D})"
                    : $"{current.ClassName} '{label}' ({current.Guid:D})");
            }
        }
        var selfLabel = value is IPartOfSpeech or IMoInflClass or IMoStemName or IMoInflAffixSlot or ILexEntryInflType
            ? FeatureHolderLabel(value) : null;
        var head = selfLabel is null
            ? $"a {value.ClassName} ({value.Guid:D})"
            : $"a {value.ClassName} '{selfLabel}' ({value.Guid:D})";
        return parts.Count == 0 ? head : $"{head} of {string.Join(" of ", parts)}";
    }

    private static string? FeatureHolderLabel(ICmObject item)
    {
        var name = item switch
        {
            IMoStemName stemName => stemName.Name.BestAnalysisAlternative.Text,
            IMoInflClass inflClass => inflClass.Name.BestAnalysisAlternative.Text,
            IMoInflAffixSlot slot => slot.Name.BestAnalysisAlternative.Text,
            IPartOfSpeech pos => pos.Name.BestAnalysisAlternative.Text,
            ILexEntryInflType inflType => inflType.Name.BestAnalysisAlternative.Text,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(name) || name == "***" ? null : name;
    }

    private static bool IsOwnedBy(ICmObject value, ICmObject owner)
    {
        for (var current = value.Owner; current is not null; current = current.Owner)
            if (current.Guid == owner.Guid) return true;
        return false;
    }
}
