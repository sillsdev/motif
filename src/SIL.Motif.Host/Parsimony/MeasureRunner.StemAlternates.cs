using System.Text.Json;
using SIL.Motif.Contract.Parsimony;

namespace SIL.Motif.Host.Parsimony;

public static partial class MeasureRunner
{
    private const int MaxUnificationDepth = 64;

    private sealed record StemAlternateShapeKey(
        string MorphType,
        bool IsAbstract,
        string Forms,
        string PhoneEnvironments,
        string InflectionClasses);

    internal static ParsimonyMeasureResult DecideSameShapeStemNameAlternates(MeasureDefinition measure,
        StemAlternatesInput input, MeasureContext context)
    {
        var findings = new List<ParsimonyFinding>();
        long eligible = 0;
        long redundant = 0;
        foreach (var entry in input.Entries.OrderBy(item => item.EntryGuid, StringComparer.Ordinal))
        {
            context.Cancellation.ThrowIfCancellationRequested();
            if (entry.Allomorphs.Count < 2) continue;
            var maxOrdinal = entry.Allomorphs.Max(item => item.Ordinal);
            var stemNamedAlternates = entry.Allomorphs
                .Where(item => item.Ordinal < maxOrdinal && item.FormClass == "stem" &&
                    !string.IsNullOrEmpty(item.StemNameGuid) && item.Forms.Count > 0)
                .ToArray();
            if (stemNamedAlternates.Length < 2) continue;
            eligible += stemNamedAlternates.Length;

            foreach (var group in stemNamedAlternates.GroupBy(ShapeKeyOf)
                         .OrderBy(item => item.Key.MorphType, StringComparer.Ordinal)
                         .ThenBy(item => item.Key.IsAbstract)
                         .ThenBy(item => item.Key.Forms, StringComparer.Ordinal)
                         .ThenBy(item => item.Key.PhoneEnvironments, StringComparer.Ordinal)
                         .ThenBy(item => item.Key.InflectionClasses, StringComparer.Ordinal))
            {
                var members = group.OrderBy(item => item.Guid, StringComparer.Ordinal).ToArray();
                var distinctStemNames = members.Select(item => item.StemNameGuid!)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                if (distinctStemNames.Length < 2) continue;

                redundant += distinctStemNames.Length - 1;
                var memberIds = members.Select(item => item.Guid).ToArray();
                var identity = ParsimonyFindingIdentity.SameShapeStemNameIdentity(entry.EntryGuid, memberIds);
                var digest = JsonSerializer.Serialize(new
                {
                    entryGuid = entry.EntryGuid,
                    morphType = group.Key.MorphType,
                    isAbstract = group.Key.IsAbstract,
                    forms = group.Key.Forms,
                    phoneEnvironments = group.Key.PhoneEnvironments,
                    inflectionClasses = group.Key.InflectionClasses,
                    members = memberIds,
                    stemNames = distinctStemNames,
                });
                var stemDescriptions = distinctStemNames.Select(id => DescribeStemName(id, input.StemNames));
                var limitations = new List<string>
                {
                    $"Entry {entry.EntryGuid} carries {members.Length} stem alternates ({string.Join(", ", memberIds)}) " +
                    $"with identical form, phone environments, abstractness, morph type ({group.Key.MorphType}), " +
                    $"and inflection classes, differing only in stem name ({string.Join(", ", stemDescriptions)}).",
                    "Per Black Parsing Conceptual Introduction §3.7.1, one MoStemName may hold multiple " +
                    "feature-structure regions (MoStemName.Regions); consolidate these alternates onto a shared " +
                    "multi-region stem name via compose-batch.",
                };
                findings.Add(new ParsimonyFinding(
                    ParsimonyFindingIdentity.GroupFindingId(measure.Id, identity), measure.Id, measure.Axis,
                    measure.Tier,
                    new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group, identity,
                        GroupKind: ParsimonyGroupKind.StemNameSameShape),
                    ParsimonyFindingIdentity.EntryGroupKey(entry.EntryGuid),
                    new ParsimonyMeasureNumber(distinctStemNames.Length - 1, members.Length, measure.Unit),
                    measure.Threshold!,
                    MeasureEvidence.Compute(measure, context.Digest, digest),
                    memberIds.Select(id => EvidenceReference(context.BundleId, ParsimonyViews.AllomorphContext,
                        new { objectGuid = id })).ToArray(),
                    measure.RecipeLink, limitations, ParsimonyVerification.NotRun));
            }
        }
        var ordered = findings.OrderBy(item => item.FindingId, StringComparer.Ordinal).ToArray();
        return Result(measure, ParsimonyMeasureStatus.Computed, eligible, redundant, ordered, null);
    }

    internal static ParsimonyMeasureResult DecideLexemeEqualStemNameAlternates(MeasureDefinition measure,
        StemAlternatesInput input, MeasureContext context)
    {
        if (!input.HasAnalysisEvidence)
            return Result(measure, ParsimonyMeasureStatus.Inconclusive, 0, 0, [],
                "Analysis evidence (WfiMorphBundle / text occurrences) is not attached, so zero external referrers " +
                "cannot be verified for safe-drop detection.",
                "analysis evidence is not attached, so external referrers to stem-named alternates cannot be checked.");
        if (!input.HasStatementReferenceTable)
            return Result(measure, ParsimonyMeasureStatus.Inconclusive, 0, 0, [],
                "Statement references are unavailable in the grammar facts, so zero external rule referrers cannot " +
                "be verified for safe-drop detection.",
                "the grammar facts do not include statement references, so external referrers cannot be checked.");
        if (!input.HasMsaStemNameTable)
            return Result(measure, ParsimonyMeasureStatus.Inconclusive, 0, 0, [],
                "Derivational affix stem-name restrictions are unavailable in the grammar facts, so safe-drop " +
                "detection cannot verify that no affix requires this stem name.",
                "the grammar facts do not include derivational affix stem-name restrictions, so safe drops cannot be verified.");
        if (!input.HasCompleteRegionTables)
            return Result(measure, ParsimonyMeasureStatus.Inconclusive, 0, 0, [],
                "Stem-name region feature tables are incomplete in the grammar facts, so sibling region overlap " +
                "cannot be verified for safe-drop detection.",
                "the grammar facts do not include complete stem-name region tables, so region overlap cannot be checked.");

        var findings = new List<ParsimonyFinding>();
        long eligible = 0;
        foreach (var entry in input.Entries.OrderBy(item => item.EntryGuid, StringComparer.Ordinal))
        {
            context.Cancellation.ThrowIfCancellationRequested();
            if (entry.Allomorphs.Count < 2) continue;
            var orderedAllomorphs = entry.Allomorphs.OrderBy(item => item.Ordinal).ToArray();
            var lexeme = orderedAllomorphs[^1];
            if (lexeme.FormClass != "stem" || lexeme.Forms.Count == 0) continue;

            var stemNamedAlternates = orderedAllomorphs[..^1]
                .Where(item => item.FormClass == "stem" && !string.IsNullOrEmpty(item.StemNameGuid))
                .OrderBy(item => item.Guid, StringComparer.Ordinal)
                .ToArray();
            if (stemNamedAlternates.Length == 0) continue;

            eligible += stemNamedAlternates.Length;
            // Guard (b): the lexeme form itself must carry no stem name.
            if (!string.IsNullOrEmpty(lexeme.StemNameGuid)) continue;

            var lexemeShape = ShapeKeyOf(lexeme);
            foreach (var alt in stemNamedAlternates)
            {
                if (alt.Forms.Count == 0) continue;
                // Guard (a): forms, phone environments, abstractness, morph type, and inflection classes match.
                if (ShapeKeyOf(alt) != lexemeShape) continue;
                // Guard (c): the alternate's stem name must be completely known and disjoint from every sibling's regions.
                if (!HasCompleteNonEmptyRegions(alt.StemNameGuid!, input.StemNames)) continue;
                var overlapsSibling = stemNamedAlternates.Any(sibling =>
                    sibling.Guid != alt.Guid &&
                    StemNamesCanOverlap(alt.StemNameGuid!, sibling.StemNameGuid!, input.StemNames));
                if (overlapsSibling) continue;
                // Guard (d): zero external referrers or derivational affix stem-name restrictions.
                if (input.ExternalAllomorphReferrers.Contains(alt.Guid)) continue;
                if (input.StemNamesRequiredByAffixes.Contains(alt.StemNameGuid!)) continue;

                var identity = ParsimonyFindingIdentity.LexemeEqualStemNameIdentity(entry.EntryGuid, alt.Guid);
                var digest = JsonSerializer.Serialize(new
                {
                    entryGuid = entry.EntryGuid,
                    alternateGuid = alt.Guid,
                    lexemeFormGuid = lexeme.Guid,
                    stemNameGuid = alt.StemNameGuid,
                    morphType = alt.MorphType,
                    isAbstract = alt.IsAbstract,
                    forms = lexemeShape.Forms,
                    phoneEnvironments = lexemeShape.PhoneEnvironments,
                    inflectionClasses = lexemeShape.InflectionClasses,
                });
                var limitations = new List<string>
                {
                    $"Entry {entry.EntryGuid} carries stem-named alternate {alt.Guid} " +
                    $"({DescribeStemName(alt.StemNameGuid!, input.StemNames)}) matching untagged lexeme form " +
                    $"{lexeme.Guid} in form, phone environments, abstractness, morph type ({alt.MorphType}), " +
                    "and inflection classes.",
                    "All four safety guards hold: matching shape, untagged lexeme form, no overlapping sibling " +
                    "stem-name regions, and zero external referrers (ad hoc prohibitions, statement references, " +
                    "WfiMorphBundle analyses, and derivational affix stem-name restrictions).",
                    "Candidate to drop via compose-batch; verify with a Trial/parser check that all approved " +
                    "readings remain unchanged.",
                };
                findings.Add(new ParsimonyFinding(
                    ParsimonyFindingIdentity.GroupFindingId(measure.Id, identity), measure.Id, measure.Axis,
                    measure.Tier,
                    new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group, identity,
                        GroupKind: ParsimonyGroupKind.StemNameLexemeEqual),
                    ParsimonyFindingIdentity.EntryGroupKey(entry.EntryGuid),
                    new ParsimonyMeasureNumber(1, stemNamedAlternates.Length, measure.Unit),
                    measure.Threshold!,
                    MeasureEvidence.Compute(measure, context.Digest, digest),
                    [EvidenceReference(context.BundleId, ParsimonyViews.AllomorphContext, new { objectGuid = alt.Guid }),
                     EvidenceReference(context.BundleId, ParsimonyViews.AllomorphContext, new { objectGuid = lexeme.Guid })],
                    measure.RecipeLink, limitations, ParsimonyVerification.NotRun));
            }
        }
        var ordered = findings.OrderBy(item => item.FindingId, StringComparer.Ordinal).ToArray();
        return Result(measure, ParsimonyMeasureStatus.Computed, eligible, ordered.Length, ordered, null);
    }

    private static StemAlternateShapeKey ShapeKeyOf(StemAllomorphFact fact) => new(
        fact.MorphType,
        fact.IsAbstract,
        FormsSignature(fact.Forms),
        PhoneEnvironmentsSignature(fact.PhoneEnvironments),
        InflectionClassesSignature(fact.InflectionClasses));

    // Exact ordered sequence preserves both set membership and order of PhoneEnv GUIDs.
    private static string PhoneEnvironmentsSignature(IReadOnlyList<string> phoneEnvironments) =>
        JsonSerializer.Serialize(phoneEnvironments);

    // InflectionClassesRC is an unordered set of GUIDs.
    private static string InflectionClassesSignature(IReadOnlyList<string> inflectionClasses) =>
        JsonSerializer.Serialize(inflectionClasses.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    private static string DescribeStemName(string guid, IReadOnlyDictionary<string, StemNameFact> stemNames) =>
        stemNames.TryGetValue(guid, out var info) && !string.IsNullOrWhiteSpace(info.Name)
            ? $"{info.Name} ({guid})"
            : guid;

    private static bool HasCompleteNonEmptyRegions(string stemNameGuid,
        IReadOnlyDictionary<string, StemNameFact> stemNames) =>
        stemNames.TryGetValue(stemNameGuid, out var fact) &&
        fact.Regions.Count > 0 &&
        fact.Regions.All(region => IsNodeComplete(region, 0)) &&
        fact.Regions.Count(region => region.Assignments.Count > 0) >= fact.NonEmptyRegionCount;

    private static bool IsNodeComplete(StemFeatureNodeFact node, int depth)
    {
        if (!node.IsComplete || depth > MaxUnificationDepth) return false;
        foreach (var assignment in node.Assignments)
            if (assignment.Kind == "complex" &&
                (assignment.Child is null || !IsNodeComplete(assignment.Child, depth + 1)))
                return false;
        return true;
    }

    /// <summary>
    /// Returns true if any region of <paramref name="leftGuid"/> can unify/overlap with any region of
    /// <paramref name="rightGuid"/>, or if either stem name's region data is missing/incomplete (conservative).
    /// </summary>
    internal static bool StemNamesCanOverlap(string leftGuid, string rightGuid,
        IReadOnlyDictionary<string, StemNameFact> stemNames)
    {
        if (StringComparer.Ordinal.Equals(leftGuid, rightGuid)) return true;
        if (!HasCompleteNonEmptyRegions(leftGuid, stemNames) ||
            !HasCompleteNonEmptyRegions(rightGuid, stemNames))
            return true;
        var left = stemNames[leftGuid].Regions;
        var right = stemNames[rightGuid].Regions;
        foreach (var leftRegion in left)
        foreach (var rightRegion in right)
            if (FeatureStructuresCanUnify(leftRegion, rightRegion))
                return true;
        return false;
    }

    /// <summary>
    /// Returns true when two feature-structure trees can unify (no conflicting closed value or kind mismatch
    /// at any shared feature path). Incomplete nodes or exceeded depth return true conservatively.
    /// </summary>
    internal static bool FeatureStructuresCanUnify(StemFeatureNodeFact left, StemFeatureNodeFact right, int depth = 0)
    {
        if (!left.IsComplete || !right.IsComplete || depth > MaxUnificationDepth) return true;
        foreach (var leftAssign in left.Assignments)
        foreach (var rightAssign in right.Assignments)
        {
            if (!StringComparer.Ordinal.Equals(leftAssign.FeatureGuid, rightAssign.FeatureGuid)) continue;
            if (leftAssign.Kind is not ("closed" or "complex") || rightAssign.Kind is not ("closed" or "complex"))
                return true;
            if (!StringComparer.Ordinal.Equals(leftAssign.Kind, rightAssign.Kind)) return false;
            if (leftAssign.Kind == "closed")
            {
                if (!StringComparer.Ordinal.Equals(leftAssign.ValueGuid, rightAssign.ValueGuid))
                    return false;
            }
            else
            {
                if (leftAssign.Child is null || rightAssign.Child is null) return true;
                if (!FeatureStructuresCanUnify(leftAssign.Child, rightAssign.Child, depth + 1))
                    return false;
            }
        }
        return true;
    }
}
