using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Builds identity-checked member edits for an existing segment natural class.</summary>
public static class EditNaturalClassComposer
{
    private const string ConstructName = "EditNaturalClass";
    private const string Rationale = "Authored by the EditNaturalClass composer.";

    /// <summary>Composes segment-member additions/removals and/or guarded name/abbreviation edits.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditNaturalClassIntent intent,
        bool checkExpected = true)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var hasExpected = intent.ExpectedMembers is not null;
        var hasMembers = intent.Members is not null;
        if (hasExpected != hasMembers)
            throw new InvalidOperationException(
                $"'{ConstructName}': 'expectedMembers' and 'members' must be supplied together.");
        if (!hasMembers && intent.Rename is null)
            throw new InvalidOperationException(
                $"'{ConstructName}': give expectedMembers with members, or writingSystem with expectedName/name and/or expectedAbbreviation/abbreviation, or both.");

        var naturalClass = ResolveSegmentClass(cache, intent.Target);
        var memberOps = hasMembers
            ? BuildMemberEdits(cache, naturalClass, intent.Target, intent.ExpectedMembers!, intent.Members!, checkExpected)
            : Array.Empty<OperationEnvelope>();
        if (intent.Rename is not { } rename) return memberOps;
        var renameOps = NaturalClassRenameAuthoring.Build(cache, naturalClass, intent.Target, rename,
            checkExpected, ConstructName, Rationale, memberOps);
        return memberOps.Concat(renameOps).ToArray();
    }

    private static IReadOnlyList<OperationEnvelope> BuildMemberEdits(
        LcmCache cache, IPhNCSegments naturalClass, CanonicalId target,
        IReadOnlyList<CanonicalId> expectedMembers, IReadOnlyList<CanonicalId> desiredMembers, bool checkExpected)
    {
        var expected = Unique(expectedMembers, "expectedMembers");
        var desired = Unique(desiredMembers, "members");
        if (expected.Length == 0 || desired.Length == 0)
            throw new InvalidOperationException($"'{ConstructName}': a segment class must have at least one member.");

        var current = naturalClass.SegmentsRC.Select(SoundSystemAuthoring.Id).ToArray();
        if (checkExpected && !current.ToHashSet(CanonicalId.ByGuid).SetEquals(expected))
            throw new InvalidOperationException(
                $"'{ConstructName}': target '{target.Value}' members differ from the expected member list.");

        var currentSet = current.ToHashSet(CanonicalId.ByGuid);
        var desiredSet = desired.ToHashSet(CanonicalId.ByGuid);
        // A member the edit leaves alone is not re-validated: one phoneme without a code must not freeze its class.
        foreach (var member in desired.Where(member => !currentSet.Contains(member)))
            _ = SoundSystemAuthoring.RequirePhoneme(cache, member);
        // A member spelled two ways is one member: removals use the live spelling, additions the authored one.
        return currentSet.Except(desiredSet, CanonicalId.ByGuid).OrderBy(id => id.CanonicalSuffix, StringComparer.Ordinal)
            .Select(id => ReferenceOperation(PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments, target, id))
            .Concat(desiredSet.Except(currentSet, CanonicalId.ByGuid).OrderBy(id => id.CanonicalSuffix, StringComparer.Ordinal)
                .Select(id => ReferenceOperation(PhNCSegmentsSegmentsOperationKinds.AddRefSegments, target, id)))
            .ToArray();
    }

    /// <summary>Kind of the related object that warns a class keeps a member the parser cannot load.</summary>
    public const string CodelessMemberKind = "natural-class-member-without-code";

    /// <summary>
    /// Warns, naming the phoneme and the class, about each member the edited class keeps without a usable vernacular
    /// code. The parser's loader skips it and drops the whole class silently; an allomorph environment that uses the class is dropped.
    /// </summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadCodelessMemberWarnings(LcmCache cache, EditNaturalClassIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.Members is null) return [];
        var naturalClass = ResolveSegmentClass(cache, intent.Target);
        var wanted = intent.Members.ToHashSet(CanonicalId.ByGuid);
        return naturalClass.SegmentsRC.Where(member => wanted.Contains(SoundSystemAuthoring.Id(member)))
            .OfType<IPhPhoneme>().Where(member => !SoundSystemAuthoring.HasUsableCode(cache, member))
            .OrderBy(member => member.Guid)
            .Select(member => new ComposedRelatedObject(CodelessMemberKind, SoundSystemAuthoring.Id(member).Value,
                $"Phoneme '{SoundSystemAuthoring.PhonemeLabel(member)}' in class {NaturalClassDisplayName(naturalClass)} has no usable vernacular code; " +
                "the parser skips the phoneme and drops the whole class silently; an allomorph environment that uses the class is dropped. " +
                "Next: give it a code with compose-edit-phoneme, or remove it from the class.")).ToArray();
    }

    /// <summary>Returns the environments, rules and insertions that use the target segment class.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, EditNaturalClassIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        _ = ResolveSegmentClass(cache, intent.Target);
        return ReadAffectedUsers(cache, intent.Target);
    }

    /// <summary>Returns the environments rewritten by an abbreviation change in the intent.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadRewrittenEnvironments(LcmCache cache, EditNaturalClassIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        return NaturalClassRenameAuthoring.ReadRewrittenEnvironments(cache, intent.Target, intent.Rename, ConstructName);
    }

    /// <summary>Returns the declared users of an existing project natural class.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, CanonicalId target)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var naturalClass = ResolveNaturalClass(cache, target);
        var abbreviation = naturalClass.Abbreviation.BestAnalysisAlternative.Text;

        var data = cache.LangProject.PhonologicalDataOA;
        var environments = string.IsNullOrWhiteSpace(abbreviation) || abbreviation == "***"
            ? Enumerable.Empty<ComposedRelatedObject>()
            : data.EnvironmentsOS
                .Where(environment => environment.StringRepresentation?.Text?.Contains(
                    $"[{abbreviation}]", StringComparison.Ordinal) == true)
                .Select(environment => new ComposedRelatedObject("environment", Id(environment),
                    ReadName(environment.Name.BestAnalysisAlternative.Text, environment.Guid)));
        var rules = data.PhonRulesOS.OfType<IPhSegmentRule>()
            .Where(rule => RuleContexts(rule).OfType<IPhSimpleContextNC>()
                .Any(context => context.FeatureStructureRA?.Guid == naturalClass.Guid))
            .Select(rule => new ComposedRelatedObject("phonological-rule", Id(rule),
                ReadName(rule.Name.BestAnalysisAlternative.Text, rule.Guid)));
        var insertions = cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances()
            .OfType<IMoInsertNC>()
            .Where(insertion => insertion.ContentRA?.Guid == naturalClass.Guid)
            .Select(insertion => new ComposedRelatedObject("morphological-insertion", Id(insertion),
                "Natural-class insertion"));
        return environments.Concat(rules).Concat(insertions).DistinctBy(user => (user.Kind, user.Id))
            .OrderBy(user => user.Kind, StringComparer.Ordinal)
            .ThenBy(user => user.Id, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Resolves one canonical identity, natural-class name or abbreviation in the loaded project.</summary>
    /// <remarks>Names use Unicode canonical decomposition (NFD) and ordinal case-insensitive equality, without trimming.</remarks>
    /// <param name="cache">The loaded project to search.</param>
    /// <param name="reference">A canonical identity or exact natural-class name or abbreviation.</param>
    /// <returns>The canonical identity for the resolved project natural class.</returns>
    /// <exception cref="ArgumentNullException">The cache or reference is null.</exception>
    /// <exception cref="InvalidOperationException">The reference is missing or names more than one natural class.</exception>
    public static CanonicalId ResolveNaturalClassReference(LcmCache cache, string reference)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(reference);
        if (CanonicalId.TryParse(reference, out var id))
        {
            _ = ResolveNaturalClass(cache, id);
            return id;
        }

        var naturalClasses = cache.LangProject.PhonologicalDataOA.NaturalClassesOS.ToArray();
        var matches = naturalClasses.Where(naturalClass => NaturalClassNames(naturalClass)
            .Any(name => SameName(name, reference))).ToArray();
        if (matches.Length == 1) return SoundSystemAuthoring.Id(matches[0]);

        var candidates = matches.Length > 0 ? matches : naturalClasses.Where(naturalClass => NaturalClassNames(naturalClass)
            .Any(name => ContainsName(name, reference))).ToArray();
        var fallback = candidates.Length == 0;
        if (fallback) candidates = naturalClasses;
        var ordered = candidates.OrderBy(NaturalClassDisplayName, StringComparer.Ordinal)
            .ThenBy(naturalClass => naturalClass.Guid);
        var candidateText = string.Join(", ", (fallback ? ordered.Take(12) : ordered)
            .Select(naturalClass => $"{NaturalClassDisplayName(naturalClass)} [{SoundSystemAuthoring.Id(naturalClass).Value}]"));
        if (candidateText.Length == 0) candidateText = "none";
        var status = matches.Length == 0 ? "was not found" : "is ambiguous";
        var guidance = fallback ? $" Total: {candidates.Length}. Use motif_query(from=objects, where=class is natural_class) for the full list." : "";
        throw new InvalidOperationException(
            $"'{ConstructName}': natural class reference '{reference}' {status}. Candidates: {candidateText}.{guidance}");
    }

    private static IPhNCSegments ResolveSegmentClass(LcmCache cache, CanonicalId id)
    {
        var naturalClass = ResolveNaturalClass(cache, id);
        return naturalClass as IPhNCSegments ?? throw new InvalidOperationException(
            $"'{ConstructName}': target '{id.Value}' is not a segment class and cannot change subtype in place.");
    }

    private static IPhNaturalClass ResolveNaturalClass(LcmCache cache, CanonicalId id)
    {
        var naturalClass = ReferenceFieldLowering.Resolve<IPhNaturalClass>(cache, id, ConstructName);
        if (!cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Contains(naturalClass))
            throw new InvalidOperationException($"'{ConstructName}': natural class '{id.Value}' is not owned by this project.");
        return naturalClass;
    }

    private static IEnumerable<string> NaturalClassNames(IPhNaturalClass naturalClass)
    {
        var name = naturalClass.Name.BestAnalysisAlternative.Text;
        var abbreviation = naturalClass.Abbreviation.BestAnalysisAlternative.Text;
        if (!string.IsNullOrWhiteSpace(name) && name != "***") yield return name;
        if (!string.IsNullOrWhiteSpace(abbreviation) && abbreviation != "***") yield return abbreviation;
    }

    private static string NaturalClassDisplayName(IPhNaturalClass naturalClass)
    {
        var name = naturalClass.Name.BestAnalysisAlternative.Text;
        var abbreviation = naturalClass.Abbreviation.BestAnalysisAlternative.Text;
        var displayName = string.IsNullOrWhiteSpace(name) || name == "***"
            ? abbreviation
            : string.IsNullOrWhiteSpace(abbreviation) || abbreviation == "***" || SameName(name, abbreviation)
                ? name
                : $"{name} ({abbreviation})";
        return string.IsNullOrWhiteSpace(displayName) ? SoundSystemAuthoring.Id(naturalClass).Value : displayName;
    }

    private static bool SameName(string left, string right) =>
        string.Equals(left.Normalize(NormalizationForm.FormD), right.Normalize(NormalizationForm.FormD),
            StringComparison.OrdinalIgnoreCase);

    private static bool ContainsName(string name, string reference) =>
        name.Normalize(NormalizationForm.FormD).Contains(reference.Normalize(NormalizationForm.FormD),
            StringComparison.OrdinalIgnoreCase);

    private static CanonicalId[] Unique(IReadOnlyList<CanonicalId> ids, string name)
    {
        if (ids.Distinct(CanonicalId.ByGuid).Count() != ids.Count)
            throw new InvalidOperationException($"'{ConstructName}': '{name}' must contain unique identities.");
        return ids.ToArray();
    }

    internal static IEnumerable<IPhPhonContext> RuleContexts(IPhSegmentRule rule)
    {
        foreach (var context in rule.StrucDescOS)
            foreach (var nested in Flatten(context)) yield return nested;
        if (rule is not IPhRegularRule regular) yield break;
        foreach (var rhs in regular.RightHandSidesOS)
        {
            foreach (var context in rhs.StrucChangeOS)
                foreach (var nested in Flatten(context)) yield return nested;
            if (rhs.LeftContextOA is { } left)
                foreach (var nested in Flatten(left)) yield return nested;
            if (rhs.RightContextOA is { } right)
                foreach (var nested in Flatten(right)) yield return nested;
        }
    }

    private static IEnumerable<IPhPhonContext> Flatten(IPhPhonContext context)
    {
        yield return context;
        if (context is IPhIterationContext { MemberRA: { } iterated })
        {
            foreach (var nested in Flatten(iterated)) yield return nested;
            yield break;
        }
        if (context is not IPhSequenceContext sequence) yield break;
        foreach (var member in sequence.MembersRS)
            foreach (var nested in Flatten(member)) yield return nested;
    }

    private static OperationEnvelope ReferenceOperation(string kind, CanonicalId target, CanonicalId member) =>
        new(CanonicalId.Mint(), kind, target: target,
            after: JsonSerializer.SerializeToElement(new { member = member.Value }),
            rationale: "Authored by the EditNaturalClass composer.");

    private static string Id(ICmObject value) => CanonicalId.FromGuid(value.Guid).Value;

    private static string ReadName(string? name, Guid guid) =>
        string.IsNullOrWhiteSpace(name) || name == "***" ? guid.ToString("D") : name;
}
