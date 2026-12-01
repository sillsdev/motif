using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Counts the grammar in the current Baseline: templates, slots, inflection classes, natural classes, rules, features,
/// ad hoc prohibitions, entries per gloss, listed stem alternates and whole-word environments. It opens the saved
/// copy, never the live project, and needs no parser, Trial or Selection.
/// </summary>
public static class InventoryQuery
{
    /// <summary>Counts the Baseline grammar, or lists the rows of one kind.</summary>
    public static CommandOutcome<InventoryResponse> Query(InventoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = request.Kind?.Trim();
        if (kind is not null && !GrammarInventory.KindNames.Contains(kind, StringComparer.Ordinal))
            return Refused(RefusalCodes.InventoryUnknownKind, FailureReason.InvalidArgument,
                $"'{request.Kind}' is not an inventory kind. Use one of: {string.Join(", ", GrammarInventory.KindNames)}.");
        var limit = request.Limit ?? ResultPaging.DefaultLimit;
        var offset = request.CursorOffset();
        if (offset < 0 || limit is < 1 or > ResultPaging.MaxLimit)
            return Refused(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"The cursor is not one this read issued, or the limit is not from 1 to {ResultPaging.MaxLimit}.");

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<InventoryResponse>.Refused(BaselineMissingRefusal.ForProject(request.ProjectPath)),
            (database, project) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            if (baseline is null)
                return CommandOutcome<InventoryResponse>.Refused(BaselineMissingRefusal.ForProject(request.ProjectPath));
            if (!File.Exists(baseline.FwDataPath))
                return Refused(RefusalCodes.InventoryBaselineUnavailable, FailureReason.StoreInconsistent,
                    "Motif's saved copy of this project is missing from disk.");
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var inventory = GrammarInventory.Read(reader.Cache);
            var kinds = GrammarInventory.KindNames
                .Select(name => new InventoryKindSummary(name, inventory.Kinds[name].Count)).ToArray();
            InventoryListing? detail = null;
            if (kind is not null)
            {
                var rows = inventory.Kinds[kind];
                var window = ResultPaging.Window(rows, offset, limit);
                detail = new InventoryListing(kind, rows.Count, window.Count, ResultPaging.NextCursor(offset, window.Count, rows.Count), window);
            }
            return CommandOutcome<InventoryResponse>.Success(new InventoryResponse(inventory.Counts,
                new InventoryBaseline(baseline.Token.BundleDigest ?? "", baseline.PublishedUtc), kinds, detail));
        });
    }

    private static CommandOutcome<InventoryResponse> Refused(string code, FailureReason reason, string message) =>
        CommandOutcome<InventoryResponse>.Refused(new Refusal(code, reason, message));
}
