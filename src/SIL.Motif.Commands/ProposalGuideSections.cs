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

/// <summary>
/// The Guide sections a Proposal affects; delegates to <see cref="GuideSectionImpact.Compute"/>.
/// </summary>
internal static class ProposalGuideSections
{
    internal const string Created = GuideSectionImpact.Created;
    internal const string Edited = GuideSectionImpact.Edited;
    internal const string Reaffirmed = GuideSectionImpact.Reaffirmed;
    internal const string Linked = GuideSectionImpact.Linked;

    /// <summary>The most characters of an exception message an embedded answer repeats.</summary>
    private const int MessageCap = 200;

    /// <summary>A message cut to <see cref="MessageCap"/> characters, so a failure never grows an embedded answer.</summary>
    internal static string Bound(string message) => message.Length <= MessageCap ? message : message[..MessageCap] + "...";

    /// <summary>Whether <paramref name="ex"/> is a failure to read the saved project (locked, busy, damaged or unsaved), which an embedded or affected answer reports rather than throws.</summary>
    internal static bool IsReadFailure(Exception ex) => ex is IOException or InvalidDataException or InvalidOperationException
        or UnauthorizedAccessException or ProjectSavingException or ProjectBaselineBusyException
        or LcmFileLockedException or SIL.Motif.Projection.ProjectWritingSystemsUnavailableException;

    /// <summary>The sections the <paramref name="operations"/> affect in <paramref name="cache"/>: Baseline sections in outline order, then the sections created.</summary>
    internal static IReadOnlyList<GuideSectionHit> Compute(GuideLinkIndex index, LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        GuideSectionImpact.Compute(index, cache, operations);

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
