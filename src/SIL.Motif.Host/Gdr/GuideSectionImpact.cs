using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Host.Gdr;

/// <summary>One Guide section a set of operations affects, with the objects it is affected through.</summary>
/// <param name="Id">The section's canonical id.</param>
/// <param name="Number">The section number; empty when it has none.</param>
/// <param name="Title">The section's name.</param>
/// <param name="Reason">One of created, changed, reaffirmed, or links-changed-object.</param>
/// <param name="Via">Canonical ids of objects the section links, owns, or sits under.</param>
/// <param name="Created">Whether the operations create the section (absent from Baseline).</param>
/// <param name="AddedCount">Distinct operations creating objects affecting this section.</param>
/// <param name="ChangedCount">Distinct operations editing or deleting objects affecting this section.</param>
public sealed record GuideSectionHit(string Id, string Number, string Title, string Reason, IReadOnlyList<string> Via,
    bool Created = false, int AddedCount = 0, int ChangedCount = 0);

/// <summary>
/// Computes which Guide sections operations affect: targets and created objects resolve in the project,
/// and sections linking, owning, or holding a sibling under the same parent join from GuideLinkIndex.
/// </summary>
public static class GuideSectionImpact
{
    public const string Created = "created", Edited = "changed", Reaffirmed = "reaffirmed", Linked = "links-changed-object";

    // Sibling collections whose creates affect Guide sections describing existing objects of the same kind.
    private static readonly IReadOnlyDictionary<string, Func<ICmObject, GuideLinkIndex, IEnumerable<ICmObject>?>> SiblingCollections =
        new Dictionary<string, Func<ICmObject, GuideLinkIndex, IEnumerable<ICmObject>?>>(StringComparer.Ordinal)
        {
            [PhPhonDataPhonRulesOperationKinds.Create] = (o, _) => (o as IPhPhonData)?.PhonRulesOS,
            [PhPhonDataEnvironmentsOperationKinds.Create] = (o, _) => (o as IPhPhonData)?.EnvironmentsOS,
            [PhPhonDataNaturalClassesOperationKinds.Create] = (o, _) => (o as IPhPhonData)?.NaturalClassesOS,
            [PhPhonDataContextsOperationKinds.Create] = (o, _) => (o as IPhPhonData)?.ContextsOS,
            [PhPhonDataFeatConstraintsOperationKinds.Create] = (o, _) => (o as IPhPhonData)?.FeatConstraintsOS,
            [PhPhonDataPhonemeSetsOperationKinds.Create] = (o, _) => (o as IPhPhonData)?.PhonemeSetsOS,
            [CompoundRuleCreateOperationKinds.Create] = (o, _) => (o as IMoMorphData)?.CompoundRulesOS,
            [AdhocProhibitionCreateOperationKinds.Create] = (o, _) => (o as IMoMorphData)?.AdhocCoProhibitionsOC,
            [PartOfSpeechAffixTemplatesOperationKinds.Create] = (o, _) => (o as IPartOfSpeech)?.AffixTemplatesOS,
            [PartOfSpeechAffixSlotsOperationKinds.Create] = (o, _) => (o as IPartOfSpeech)?.AffixSlotsOC,
            [PartOfSpeechInflectionClassesOperationKinds.Create] = (o, _) => (o as IPartOfSpeech)?.InflectionClassesOC,
            [PartOfSpeechStemNamesOperationKinds.Create] = (o, _) => (o as IPartOfSpeech)?.StemNamesOC,
            [MoInflClassSubclassesOperationKinds.Create] = (o, _) => (o as IMoInflClass)?.SubclassesOC,
            [CmPossibilityListPossibilitiesOperationKinds.Create] = (o, idx) =>
                o is ICmPossibilityList list && !list.PossibilitiesOS.Any(p => idx.ById(p.Guid) is not null) ? list.PossibilitiesOS : null,
            [CmPossibilitySubPossibilitiesOperationKinds.Create] = (o, idx) =>
                o is ICmPossibility item && idx.ById(item.Guid) is null ? item.SubPossibilitiesOS : null,
        };

    /// <summary>Sections affected by <paramref name="operations"/>: outline order, then created.</summary>
    public static IReadOnlyList<GuideSectionHit> Compute(GuideLinkIndex index, LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(operations);
        var repository = cache.ServiceLocator.ObjectRepository;
        var owners = new Dictionary<Guid, Guid>();
        var createdSections = new Dictionary<Guid, (string Number, string Title)>();
        foreach (var operation in operations)
        {
            if (operation.EntityId is not { } created) continue;
            if (OwnerOf(operation) is { } owner) owners[created.ToGuid()] = owner;
            if (operation.Kind == GdrSectionOperationKinds.Create)
                createdSections[created.ToGuid()] = (Text(operation, "id"), Text(operation, "title"));
        }

        // The project object an id is, or is created under; or the created section it sits in.
        (ICmObject? Item, Guid? Section) Resolve(Guid id)
        {
            var seen = new HashSet<Guid>();
            while (seen.Add(id))
            {
                if (createdSections.ContainsKey(id)) return (null, id);
                if (repository.TryGetObject(id, out var found)) return (found, null);
                if (!owners.TryGetValue(id, out id)) return (null, null);
            }
            return (null, null);
        }

        var patternSections = index.Sections
            .SelectMany(section => section.Patterns.Select(pattern => (pattern.Id, section.Id)))
            .GroupBy(pair => pair.Item1)
            .ToDictionary(group => group.Key, group => group.First().Item2);
        var siblingCache = new Dictionary<(Guid Parent, string Kind), IReadOnlyList<GuideSection>>();
        IReadOnlyList<GuideSection> SiblingSections(ICmObject parent, string kind, Func<ICmObject, GuideLinkIndex, IEnumerable<ICmObject>?> siblings)
        {
            var key = (parent.Guid, kind);
            if (siblingCache.TryGetValue(key, out var cached)) return cached;
            var matched = new HashSet<GuideSection>();
            if (siblings(parent, index) is { } items)
                foreach (var sibling in items)
                    matched.UnionWith(index.SectionsFor(sibling));
            return siblingCache[key] = matched.Count == 0 ? [] : [.. index.Sections.Where(matched.Contains)];
        }

        var hits = new Dictionary<Guid, (string Reason, List<string> Via, HashSet<CanonicalId> Added, HashSet<CanonicalId> Changed)>();
        void Hit(Guid section, string reason, string via, CanonicalId operationId, bool isCreate)
        {
            if (!hits.TryGetValue(section, out var hit)) hit = (reason, [], [], []);
            if (!hit.Via.Contains(via)) hit.Via.Add(via);
            if (isCreate) hit.Added.Add(operationId);
            else if (reason == Linked) hit.Changed.Add(operationId);
            hits[section] = (Rank(reason) > Rank(hit.Reason) ? reason : hit.Reason, hit.Via, hit.Added, hit.Changed);
        }

        foreach (var operation in operations)
        {
            if (operation.Kind == GdrSectionOperationKinds.Create)
            {
                if (operation.EntityId is { } section) Hit(section.ToGuid(), Created, section.Value, operation.OperationId, isCreate: false);
                continue;
            }
            if (operation.Kind == GuidePatternOperationKinds.Reaffirm && operation.Target is { } pattern &&
                patternSections.TryGetValue(pattern.ToGuid(), out var ownerSection))
            {
                Hit(ownerSection, Reaffirmed, pattern.Value, operation.OperationId, isCreate: false);
                continue;
            }
            var isCreate = operation.EntityId is not null;
            if (isCreate && SiblingCollections.TryGetValue(operation.Kind, out var siblings) &&
                (operation.Target?.ToGuid() ?? OwnerOf(operation)) is { } parentId)
            {
                var (parent, _) = Resolve(parentId);
                if (parent is not null)
                    foreach (var linked in SiblingSections(parent, operation.Kind, siblings))
                        Hit(linked.Id, Linked, operation.EntityId!.Value.Value, operation.OperationId, isCreate: true);
            }
            foreach (var named in new[] { operation.Target, operation.EntityId })
            {
                if (named is not { } id) continue;
                var (item, inside) = Resolve(id.ToGuid());
                if (inside is { } created) Hit(created, Created, id.Value, operation.OperationId, isCreate: false);
                if (item is null) continue;
                var isGuideSection = false;
                for (var at = item; at is not null; at = at.Owner)
                {
                    if (index.ById(at.Guid) is { } edited)
                    {
                        isGuideSection = true;
                        Hit(edited.Id, Edited, id.Value, operation.OperationId, isCreate: false);
                    }
                    if (at is ICmPossibilityList or ILangProject) break;
                }
                // Cross-references between Guide sections do not describe grammar/lexicon objects (#2568).
                if (!isGuideSection)
                    foreach (var linked in index.SectionsFor(item))
                        Hit(linked.Id, Linked, id.Value, operation.OperationId, isCreate);
            }
        }
        var found = index.Sections.Where(section => hits.ContainsKey(section.Id))
            .Select(section =>
            {
                var hit = hits[section.Id];
                return new GuideSectionHit(section.CanonicalIdText, section.Number, section.Title, hit.Reason, hit.Via,
                    AddedCount: hit.Added.Count, ChangedCount: hit.Changed.Count);
            });
        var made = createdSections.Where(created => hits.ContainsKey(created.Key))
            .Select(created => new GuideSectionHit(CanonicalId.FromGuid(created.Key).Value, created.Value.Number, created.Value.Title,
                Created, hits[created.Key].Via, true));
        return [.. found, .. made];
    }

    private static int Rank(string reason) => reason switch
    {
        Created => 4,
        Edited => 3,
        Reaffirmed => 2,
        _ => 1,
    };

    private static string Text(OperationEnvelope operation, string name) =>
        operation.After is { ValueKind: JsonValueKind.Object } after && after.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static Guid? OwnerOf(OperationEnvelope operation) =>
        CanonicalId.TryParse(Text(operation, "owner"), out var id) || CanonicalId.TryParse(Text(operation, "parent"), out id) ? id.ToGuid() : null;
}
