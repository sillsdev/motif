using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Grammar;

/// <summary>
/// <c>grammar structure-debt</c>: the summary counts and sorted items behind shared glosses (entries per gloss),
/// one-member inflection classes, and classless entries in class-restricted categories. It reads the saved project
/// or its matching Baseline, writes nothing and runs no parser, and reports debt without blocking.
/// </summary>
public static class GrammarStructureDebtCommand
{
    /// <summary>Reads one page of structure-debt items with full counts, or writes every item with <c>--out</c>.</summary>
    public static CommandOutcome<GrammarStructureDebtResponse> Run(GrammarStructureDebtRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadPaging.Offset(request.Cursor, out var offset) is { } invalidCursor)
            return CommandOutcome<GrammarStructureDebtResponse>.Refused(invalidCursor);
        if (request.Limit is { } asked && !ResultPaging.IsValid(offset, asked))
            return CommandOutcome<GrammarStructureDebtResponse>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded)
            return CommandOutcome<GrammarStructureDebtResponse>.Refused(located.Refusal!);
        var project = located.Value!;
        var read = ProjectStoreCommand.RunOperation(request.ProjectPath, () =>
        {
            var baseline = ProjectStoreCommand.ReadExisting(request.ProjectPath, CommandOutcome<BaselineRecord?>.Success(null),
                (database, current) => CommandOutcome<BaselineRecord?>.Success(
                    new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(current)))).Value;
            var ticks = File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks;
            var full = ProjectReadCache.ReadCurrent(project, baseline, ticks,
                (cache, _) => GrammarStructureDebtReader.ReadItems(cache, Path.GetFileNameWithoutExtension(project.FullFwDataPath)));
            return CommandOutcome<GrammarStructureDebtResponse>.Success(full);
        });
        if (!read.Succeeded) return read;
        return RunWithReport(read.Value!, request, actor);
    }

    internal static CommandOutcome<GrammarStructureDebtResponse> RunWithReport(
        GrammarStructureDebtResponse report, GrammarStructureDebtRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadPaging.Offset(request.Cursor, out var offset) is { } invalidCursor)
            return CommandOutcome<GrammarStructureDebtResponse>.Refused(invalidCursor);
        if (request.Limit is { } asked && !ResultPaging.IsValid(offset, asked))
            return CommandOutcome<GrammarStructureDebtResponse>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        var total = report.SharedGlosses.Count + report.OneMemberClasses.Count + report.ClasslessEntries.Count;
        OutReceipt? receipt = null;
        if (request.Out is { } path)
        {
            var written = OutFileGuard.WriteJson(path, request.Force,
                request.Limit is null && offset == 0 ? report : report.Window(offset, request.Limit ?? int.MaxValue),
                ReadFile.RowsWritten(total, offset, request.Limit),
                request.ProjectPath, actor);
            if (written.Refusal is not null)
                return CommandOutcome<GrammarStructureDebtResponse>.Refused(written.Refusal);
            receipt = written.Receipt;
        }
        GrammarStructureDebtResponse Step(GrammarStructureDebtResponse page) =>
            request.NextStep is { } step ? page.WithNextStep(step) : page;
        var withOut = receipt is null ? report : report with { Out = receipt };
        return CommandOutcome<GrammarStructureDebtResponse>.Success(Step(ReadBudget.Fit(request.Limit ?? ResultPaging.MaxLimit,
            rows => withOut.Window(offset, rows), Step,
            reserve: ReadBudget.EnvelopeReserve, cutRow: CutSingleSharedGloss)));
    }

    private static GrammarStructureDebtResponse CutSingleSharedGloss(GrammarStructureDebtResponse page) =>
        page.SharedGlosses.Count != 1
            ? page
            : ReadBudget.CutRow(page, ReadBudget.EnvelopeReserve, cut =>
            {
                var row = page.SharedGlosses[0];
                var kept = cut.List(row.Entries, "entries") ?? [];
                var omitted = row.Entries.Count - kept.Count;
                var trimmed = row with
                {
                    Entries = kept,
                    EntriesNotShown = omitted > 0 ? omitted : null,
                };
                return page with { SharedGlosses = [trimmed] };
            });
}
