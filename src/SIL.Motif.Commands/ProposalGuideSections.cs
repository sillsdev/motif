using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>One Guide section a Proposal affects, with the objects it is affected through.</summary>
/// <param name="Section">The section.</param>
/// <param name="Edited">Whether an operation changes the section itself or something it owns.</param>
/// <param name="Via">The canonical id of each object an operation names that the section links, owns or sits under, in the order the operations name them.</param>
internal sealed record GuideSectionHit(GuideSection Section, bool Edited, IReadOnlyList<string> Via);

/// <summary>
/// The Guide sections a Proposal affects (#1282): each operation's target and created object is resolved in the project, and the
/// sections linking it or an owner of it are joined from <see cref="GuideLinkIndex"/>. A created object has no links yet, so the sections
/// of the owner it is created under are affected. A section the Proposal edits is marked <c>edited</c>.
/// </summary>
internal static class ProposalGuideSections
{
    /// <summary>The sections the <paramref name="operations"/> affect in <paramref name="cache"/>, in outline order.</summary>
    internal static IReadOnlyList<GuideSectionHit> Compute(GuideLinkIndex index, LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var owners = new Dictionary<Guid, Guid>();
        foreach (var operation in operations)
            if (operation.EntityId is { } created && OwnerOf(operation) is { } owner) owners[created.ToGuid()] = owner;

        ICmObject? Resolve(Guid id)
        {
            var seen = new HashSet<Guid>();
            while (seen.Add(id))
            {
                if (repository.TryGetObject(id, out var found)) return found;
                if (!owners.TryGetValue(id, out id)) return null;
            }
            return null;
        }

        var hits = new Dictionary<GuideSection, (bool Edited, List<string> Via)>();
        void Hit(GuideSection section, bool edited, string via)
        {
            if (!hits.TryGetValue(section, out var hit)) hit = (false, []);
            if (!hit.Via.Contains(via)) hit.Via.Add(via);
            hits[section] = (hit.Edited || edited, hit.Via);
        }

        foreach (var operation in operations)
            foreach (var named in new[] { operation.Target, operation.EntityId })
            {
                if (named is not { } id || Resolve(id.ToGuid()) is not { } item) continue;
                foreach (var section in index.SectionsFor(item)) Hit(section, false, id.Value);
                for (var at = item; at is not null; at = at.Owner)
                {
                    if (index.ById(at.Guid) is { } edited) Hit(edited, true, id.Value);
                    if (at is ICmPossibilityList or ILangProject) break;
                }
            }
        return [.. index.Sections.Where(hits.ContainsKey).Select(section => new GuideSectionHit(section, hits[section].Edited, hits[section].Via))];
    }

    private static Guid? OwnerOf(OperationEnvelope operation) =>
        operation.After is { ValueKind: JsonValueKind.Object } after && after.TryGetProperty("owner", out var owner) &&
        owner.ValueKind == JsonValueKind.String && CanonicalId.TryParse(owner.GetString(), out var id) ? id.ToGuid() : null;

    /// <summary>The first <see cref="GuideSectionsAffected.Shown"/> of <paramref name="hits"/>, with the command that lists the rest.</summary>
    internal static GuideSectionsAffected Summarize(IReadOnlyList<GuideSectionHit> hits, string proposalId) => new(hits.Count,
        [.. hits.Take(GuideSectionsAffected.Shown).Select(hit => new AffectedGuideSection(hit.Section.CanonicalIdText, hit.Section.Number, hit.Section.Title, hit.Edited))],
        hits.Count > GuideSectionsAffected.Shown ? $"motif query guide --project <fwdata> --at {proposalId} --affected" : null);

    /// <summary>
    /// The sections Proposal <paramref name="proposalId"/> affects, from the Guide of the current Baseline (the saved project when it
    /// has none). A Guide that cannot be read is said so in <see cref="GuideSectionsAffected.Unavailable"/>, never a failure of the read it joins.
    /// </summary>
    internal static GuideSectionsAffected Read(MotifDatabase database, ProjectLocator project, string proposalId)
    {
        try
        {
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            return ProjectReadCache.ReadCurrent(project, baseline, File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks, (cache, _) =>
            {
                var operations = AffectedSubject.OperationsOf(database, proposalId, cache);
                return operations.Succeeded
                    ? Summarize(Compute(GuideSubject.IndexOf(cache), cache, operations.Value!), proposalId)
                    : new GuideSectionsAffected(0, [], Unavailable: operations.Refusal!.Message);
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ProjectSavingException or ProjectBaselineBusyException
            or LcmFileLockedException or SIL.Motif.Projection.ProjectWritingSystemsUnavailableException)
        {
            return new GuideSectionsAffected(0, [], Unavailable: "The saved project could not be read: " + ex.Message);
        }
    }
}
