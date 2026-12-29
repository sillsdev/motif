using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>One Guide section a Proposal affects, with the objects it is affected through.</summary>
/// <param name="Id">The section's canonical id.</param>
/// <param name="Number">The section number; empty when it has none.</param>
/// <param name="Title">The section's name.</param>
/// <param name="Reason"><c>created</c>, <c>changed</c>, <c>reaffirmed</c> or <c>links-changed-object</c>.</param>
/// <param name="Via">The canonical id of each object an operation names that the section links, owns or sits under, in the order the operations name them.</param>
/// <param name="Created">Whether the Proposal creates the section, so the Baseline Guide does not hold it.</param>
/// <param name="AddedCount">How many distinct operations created objects affecting this section.</param>
/// <param name="ChangedCount">How many distinct operations edited or deleted objects affecting this section.</param>
internal sealed record GuideSectionHit(string Id, string Number, string Title, string Reason, IReadOnlyList<string> Via, bool Created = false,
    int AddedCount = 0, int ChangedCount = 0);

/// <summary>
/// The Guide sections a Proposal affects: each operation's target and created object is resolved in the project, and the
/// sections linking it, an owner of it, or (for grammar creates) a sibling of the same kind under the same parent are joined from
/// <see cref="GuideLinkIndex"/> of the Baseline. A section the Proposal creates, edits or reaffirms is marked accordingly.
/// Links the Proposal itself adds are not followed: the Guide is not read at the Proposal's state yet.
/// </summary>
internal static class ProposalGuideSections
{
    internal const string Created = "created", Edited = "changed", Reaffirmed = "reaffirmed", Linked = "links-changed-object";

    // Sibling collections whose creates affect any Guide section describing existing objects of the same kind.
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

    /// <summary>The most characters of an exception message an embedded answer repeats.</summary>
    private const int MessageCap = 200;

    /// <summary>A message cut to <see cref="MessageCap"/> characters, so a failure never grows an embedded answer.</summary>
    internal static string Bound(string message) => message.Length <= MessageCap ? message : message[..MessageCap] + "...";

    /// <summary>Whether <paramref name="ex"/> is a failure to read the saved project (locked, busy, damaged or unsaved), which an embedded or affected answer reports rather than throws.</summary>
    internal static bool IsReadFailure(Exception ex) => ex is IOException or InvalidDataException or InvalidOperationException
        or UnauthorizedAccessException or ProjectSavingException or ProjectBaselineBusyException
        or LcmFileLockedException or SIL.Motif.Projection.ProjectWritingSystemsUnavailableException;

    /// <summary>The sections the <paramref name="operations"/> affect in <paramref name="cache"/>: Baseline sections in outline order, then the sections created.</summary>
    internal static IReadOnlyList<GuideSectionHit> Compute(GuideLinkIndex index, LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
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

        // The Baseline object an id is, or is created under; or the created section it sits in.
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
                foreach (var linked in index.SectionsFor(item)) Hit(linked.Id, Linked, id.Value, operation.OperationId, isCreate);
                for (var at = item; at is not null; at = at.Owner)
                {
                    if (index.ById(at.Guid) is { } edited) Hit(edited.Id, Edited, id.Value, operation.OperationId, isCreate: false);
                    if (at is ICmPossibilityList or ILangProject) break;
                }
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
            .Select(created => new GuideSectionHit(CanonicalId.FromGuid(created.Key).Value, created.Value.Number, created.Value.Title, Created, hits[created.Key].Via, true));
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

    /// <summary>The first <see cref="GuideSectionsAffected.Shown"/> of <paramref name="hits"/>, or every section when <paramref name="includeAll"/> is true, with the command that lists the rest.</summary>
    internal static GuideSectionsAffected Summarize(IReadOnlyList<GuideSectionHit> hits, string proposalId, bool includeAll = false) => new(hits.Count,
        [.. (includeAll ? hits : hits.Take(GuideSectionsAffected.Shown)).Select(hit => new AffectedGuideSection(hit.Id, hit.Number, hit.Title, hit.Reason, hit.AddedCount, hit.ChangedCount))],
        !includeAll && hits.Count > GuideSectionsAffected.Shown ? $"motif query guide --project <fwdata> --at {proposalId} --affected" : null);

    /// <summary>
    /// The sections Proposal <paramref name="proposalId"/> affects, from the Guide of the current Baseline (the saved project when it
    /// has none). A Guide that cannot be read is said so in <see cref="GuideSectionsAffected.Unavailable"/>, never a failure of the read it joins.
    /// </summary>
    internal static GuideSectionsAffected Read(MotifDatabase database, ProjectLocator project, string proposalId, bool includeAll = false)
    {
        try
        {
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            return ProjectReadCache.ReadCurrent(project, baseline, File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks,
                (cache, _) => Of(database, cache, proposalId, includeAll));
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return Unreadable(ex);
        }
    }

    /// <summary><see cref="Read"/> from the saved project as <paramref name="reads"/> holds it.</summary>
    internal static GuideSectionsAffected ReadShared(MotifDatabase database, ProjectLocator project, string proposalId,
        SIL.Motif.Commands.Review.TrialProjectRead reads)
    {
        try
        {
            return reads.GuideSections ??
                reads.ReadSaved(database, project, cache => Of(database, cache, proposalId, includeAll: false));
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return Unreadable(ex);
        }
    }

    private static GuideSectionsAffected Unreadable(Exception ex) =>
        new(0, [], Unavailable: "The saved project could not be read: " + Bound(ex.Message));

    /// <summary>The sections of <paramref name="proposalId"/> from an open project.</summary>
    internal static GuideSectionsAffected Of(MotifDatabase database, LcmCache cache, string proposalId, bool includeAll)
    {
        var operations = SIL.Motif.Commands.Affected.AffectedRunner.OperationsOf(database, proposalId, cache);
        return operations.Succeeded
            ? Summarize(Compute(GuideSubject.IndexOf(cache), cache, operations.Value!), proposalId, includeAll)
            : new GuideSectionsAffected(0, [], Unavailable: Bound(operations.Refusal!.Message));
    }

    /// <summary>
    /// The pattern reaffirmations Proposal <paramref name="proposalId"/> makes (#1459), read from its own operations; null when it makes none
    /// or the Proposal cannot be read, which the rest of the report already says.
    /// </summary>
    internal static GuideReaffirmations? Reaffirmations(MotifDatabase database, string proposalId)
    {
        try
        {
            var repository = new ProposalRepository(database);
            var normalized = ProposalCommands.NormalizeId(proposalId);
            var record = repository.Get(CanonicalId.Parse(normalized));
            if (record.DraftName is null) (record, _) = repository.GetFinalized(CanonicalId.Parse(normalized));
            var proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
            var items = new List<GuideReaffirmation>();
            foreach (var operation in proposal.Operations.Where(operation => operation.Kind == GuidePatternOperationKinds.Reaffirm && operation.Target is not null && operation.After is not null))
            {
                var after = operation.After!.Value;
                items.Add(new GuideReaffirmation(operation.Target!.Value.Value,
                    after.TryGetProperty("by", out var by) ? by.GetString() ?? "" : "", after.TryGetProperty("reason", out var reason) ? reason.GetString() ?? "" : ""));
            }
            return items.Count == 0 ? null : new GuideReaffirmations(items.Count, [.. items.Take(GuideReaffirmations.Shown)],
                items.Count > GuideReaffirmations.Shown ? $"motif proposal show --project <fwdata> {normalized}" : null);
        }
        catch (Exception ex) when (IsReadFailure(ex) || ex is KeyNotFoundException or System.Text.Json.JsonException or ArgumentException)
        {
            return null;
        }
    }
}
