using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

// What the item reads show of the Proposals that resolve it.
public static partial class BacklogCommands
{
    // The views with each resolving Proposal's state, latest Trial and Apply record.
    private static IReadOnlyList<BacklogItemView> WithProposals(MotifDatabase database, ProjectLocator project,
        IReadOnlyList<BacklogItemView> views)
    {
        var ids = views.SelectMany(view => view.Links).Where(link => link.Kind == BacklogLinkKinds.Resolves)
            .Select(link => link.Ref).ToHashSet(StringComparer.Ordinal);
        var items = new Dictionary<string, BacklogProposalItem>(StringComparer.Ordinal);
        if (ids.Count > 0)
        {
            var repository = new ProposalRepository(database);
            var trials = Trials.LatestForAll(database, project, null, ids.Contains, null);
            var applied = ProposalAppliedRecord.ReadAppliedLog(database, ids.Contains);
            foreach (var id in ids)
            {
                ProposalRecord record;
                try { record = repository.Get(CanonicalId.Parse(id)); }
                catch (KeyNotFoundException) { continue; }
                var trial = trials.GetValueOrDefault(id);
                var log = applied.GetValueOrDefault(id);
                // Apply releases the Trial jobs; the Receipt keeps the result, or at least that there was one.
                var applying = ProposalLifecycle.Parse(record.Status) == ProposalStatus.Applied;
                var kept = applying ? log?.Trial : null;
                var released = trial is null && applying && log is { Tried: true };
                items[id] = new BacklogProposalItem(id, record.DraftName, record.Label, StateOf(record.Status), record.Status,
                    kept is not null ? new TrialStanding(kept.Standing, kept.Reason) : released ? null : TrialStanding.Of(trial),
                    kept?.JobId ?? trial?.JobId, kept?.CompletedUtc ?? trial?.CompletedUtc, log?.By, log?.Utc, log?.Mode,
                    kept?.Gate) { TrialFromReceipt = kept is not null };
            }
        }
        return views.Select(view => view with
        {
            Proposals = [.. view.Links.Where(link => link.Kind == BacklogLinkKinds.Resolves)
                .Select(link => items.GetValueOrDefault(link.Ref)).OfType<BacklogProposalItem>()],
        }).ToList();
    }

    private static string StateOf(string status) => ProposalLifecycle.Parse(status) switch
    {
        null => "draft",
        ProposalStatus.Proposed or ProposalStatus.Deferred => "proposal",
        ProposalStatus.Applied => ProposalLifecycle.ToWire(ProposalStatus.Applied),
        _ => "discarded",
    };
}
