using SIL.Motif.Host.Baselines;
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
/// <param name="Reason"><c>created</c>, <c>changed</c> or <c>links-changed-object</c>.</param>
/// <param name="Via">The canonical id of each object an operation names that the section links, owns or sits under, in the order the operations name them.</param>
/// <param name="Created">Whether the Proposal creates the section, so the Baseline Guide does not hold it.</param>
internal sealed record GuideSectionHit(string Id, string Number, string Title, string Reason, IReadOnlyList<string> Via, bool Created = false);

/// <summary>
/// The Guide sections a Proposal affects (#1282): each operation's target and created object is resolved in the project, and the
/// sections linking it or an owner of it are joined from <see cref="GuideLinkIndex"/> of the Baseline. A created object has no links
/// yet, so the sections of the owner it is created under are affected. A section the Proposal creates or edits is affected in its own
/// right. Links the Proposal itself adds are not followed: the Guide is not read at the Proposal's state yet (#1449).
/// </summary>
internal static class ProposalGuideSections
{
    private const string Created = "created", Edited = "changed", Linked = "links-changed-object";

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

        var hits = new Dictionary<Guid, (string Reason, List<string> Via)>();
        void Hit(Guid section, string reason, string via)
        {
            if (!hits.TryGetValue(section, out var hit)) hit = (reason, []);
            if (!hit.Via.Contains(via)) hit.Via.Add(via);
            hits[section] = (Rank(reason) > Rank(hit.Reason) ? reason : hit.Reason, hit.Via);
        }

        foreach (var operation in operations)
        {
            if (operation.Kind == GdrSectionOperationKinds.Create)
            {
                if (operation.EntityId is { } section) Hit(section.ToGuid(), Created, section.Value);
                continue;
            }
            foreach (var named in new[] { operation.Target, operation.EntityId })
            {
                if (named is not { } id) continue;
                var (item, inside) = Resolve(id.ToGuid());
                if (inside is { } created) Hit(created, Created, id.Value);
                if (item is null) continue;
                foreach (var linked in index.SectionsFor(item)) Hit(linked.Id, Linked, id.Value);
                for (var at = item; at is not null; at = at.Owner)
                {
                    if (index.ById(at.Guid) is { } edited) Hit(edited.Id, Edited, id.Value);
                    if (at is ICmPossibilityList or ILangProject) break;
                }
            }
        }
        var found = index.Sections.Where(section => hits.ContainsKey(section.Id))
            .Select(section => new GuideSectionHit(section.CanonicalIdText, section.Number, section.Title, hits[section.Id].Reason, hits[section.Id].Via));
        var made = createdSections.Where(created => hits.ContainsKey(created.Key))
            .Select(created => new GuideSectionHit(CanonicalId.FromGuid(created.Key).Value, created.Value.Number, created.Value.Title, Created, hits[created.Key].Via, true));
        return [.. found, .. made];
    }

    private static int Rank(string reason) => reason == Created ? 3 : reason == Edited ? 2 : 1;

    private static string Text(OperationEnvelope operation, string name) =>
        operation.After is { ValueKind: JsonValueKind.Object } after && after.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static Guid? OwnerOf(OperationEnvelope operation) =>
        CanonicalId.TryParse(Text(operation, "owner"), out var id) || CanonicalId.TryParse(Text(operation, "parent"), out id) ? id.ToGuid() : null;

    /// <summary>The first <see cref="GuideSectionsAffected.Shown"/> of <paramref name="hits"/>, with the command that lists the rest.</summary>
    internal static GuideSectionsAffected Summarize(IReadOnlyList<GuideSectionHit> hits, string proposalId) => new(hits.Count,
        [.. hits.Take(GuideSectionsAffected.Shown).Select(hit => new AffectedGuideSection(hit.Id, hit.Number, hit.Title, hit.Reason))],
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
            return ProjectReadCache.ReadCurrent(project, baseline, File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks,
                (cache, _) => Of(database, proposalId, cache));
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return new GuideSectionsAffected(0, [], Unavailable: "The saved project could not be read: " + Bound(ex.Message));
        }
    }

    /// <summary>
    /// As <see cref="Read"/>, from a Baseline the caller already has open. Null when the saved project has changed since
    /// that Baseline, or the read fails: <see cref="Read"/> then answers.
    /// </summary>
    internal static GuideSectionsAffected? ReadOpenBaseline(MotifDatabase database, ProjectLocator project, string proposalId)
    {
        try
        {
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            if (baseline is null || !File.Exists(baseline.FwDataPath) ||
                File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks != baseline.SourceLastWriteUtc.UtcDateTime.Ticks)
                return null;
            using var reader = BaselineReadScope.Open(baseline.FwDataPath);
            return Of(database, proposalId, reader.Cache);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return null;
        }
    }

    private static GuideSectionsAffected Of(MotifDatabase database, string proposalId, LcmCache cache)
    {
        var operations = SIL.Motif.Commands.Affected.AffectedRunner.OperationsOf(database, proposalId, cache);
        return operations.Succeeded
            ? Summarize(Compute(GuideSubject.IndexOf(cache), cache, operations.Value!), proposalId)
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
