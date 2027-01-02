using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

/// <summary>Plain-text rendering of the Source reads.</summary>
internal static class SourceTextRenderer
{
    internal static string RenderList(SourceListResponse response)
    {
        var text = new StringBuilder();
        if (response.Sources.Count == 0) text.AppendLine(response.Reason ?? "This project has no Sources.");
        foreach (var source in response.Sources) text.AppendLine(Row(source));
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        if (SIL.Motif.Contract.Query.Subjects.ReadBudget.NotShownLine(response.NotShown) is { } cutList) text.AppendLine(cutList + (response.NextStep is null ? "" : " " + response.NextStep));
        More(text, response.NextCursor, response.Sources.Count, response.Total, "Sources");
        return text.ToString();
    }

    internal static string RenderShow(SourceShowResponse response)
    {
        var source = response.Source;
        var text = new StringBuilder();
        text.AppendLine($"{source.Id}  {source.Name}");
        text.AppendLine($"Kind: {source.Kind}; status: {source.Status}; versification: {Or(source.Versification, "none")}");
        text.AppendLine($"Folder: {Or(source.Folder, "none on this machine")}");
        text.AppendLine($"Context: {Or(source.Context, "none")} ({response.ChapterCount} chapters)");
        foreach (var range in source.ContextRanges) text.AppendLine($"  {range.Book}  {range.Chapters}");
        if (source.Error is not null) text.AppendLine($"Cannot be used: {source.Error}");
        if (SIL.Motif.Contract.Query.Subjects.ReadBudget.NotShownLine(response.NotShown) is { } cutRow) text.AppendLine(cutRow + (response.NextStep is null ? "" : " " + response.NextStep));
        More(text, response.NextCursor, response.Corpus?.Documents.Count ?? 0, response.Total, "Documents");
        return text.ToString();
    }

    internal static string RenderWhere(SourceWhereResponse response)
    {
        if (response.Places.Count == 0) return "This project has no Sources." + Environment.NewLine;
        var text = new StringBuilder();
        foreach (var place in response.Places)
            text.AppendLine($"{place.Source}  {response.Ref}  {place.Place ?? place.Error ?? "unknown"}");
        More(text, response.NextCursor, response.Places.Count, response.Total, "Sources");
        return text.ToString();
    }

    internal static string RenderCurrent(CurrentGetResponse response)
    {
        if (response.Current.Count == 0) return "No Current chapter is set on this machine." + Environment.NewLine;
        var text = new StringBuilder();
        foreach (var current in response.Current)
            text.AppendLine($"{current.Source}  {current.Chapter}" + (current.Place is null ? "" : $"  {current.Place}"));
        return text.ToString();
    }

    internal static string RenderLocal(SourceLocalResponse response) =>
        $"{response.Source}  folder: {Or(response.Folder, "none")}" +
        (response.Chapter is null ? "" : $"  current: {response.Chapter}") + Environment.NewLine;

    internal static string RenderApprovalStaged(SourceApprovalStageResponse response)
    {
        var text = new StringBuilder();
        if (response.Approved > 0)
            text.AppendLine($"Approve {response.Approved} {(response.Approved == 1 ? "Occurrence" : "Occurrences")} " +
                $"in {response.Chapters} {(response.Chapters == 1 ? "chapter" : "chapters")} of Source {response.Source}.");
        if (response.Cleared > 0)
            text.AppendLine($"Clear {response.Cleared} {(response.Cleared == 1 ? "Occurrence" : "Occurrences")} of Source {response.Source}, back to a guess.");
        if (response.Approved == 0 && response.Cleared == 0) text.AppendLine($"Nothing to change in Source {response.Source}.");
        if (response.AlreadyApproved > 0) text.AppendLine($"Left alone, already approved: {response.AlreadyApproved}.");
        if (response.ApprovedOtherwise > 0) text.AppendLine($"Left alone, another analysis is approved there: {response.ApprovedOtherwise}.");
        if (response.Stale > 0) text.AppendLine($"Left alone, the earlier approval is stale: {response.Stale}.");
        foreach (var anchor in response.Conflicts)
            text.AppendLine($"{anchor}: the analysis is Disapproved as a word-wide Opinion; it is left as it is.");
        if (response.AddsApprovalsField) text.AppendLine(SIL.Motif.Scripture.SourceApprovals.AddsFieldSentence);
        if (response.Operations.Count > 0)
            text.AppendLine("Staged in the pending changes. Apply them with: motif apply --all-pending, or add --apply to the command.");
        return text.ToString().Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
    }

    internal static string RenderStaged(SourceStageResponse response) =>
        $"Staged {response.Operations.Count} change(s) for Source {response.Source} in the pending changes." +
        (response.Folder is null ? "" : $" Folder recorded: {response.Folder}.") + Environment.NewLine +
        string.Concat(response.Operations.Select(operation => $"  {operation.OperationId}  {operation.Kind}{Environment.NewLine}")) +
        string.Concat((response.Diagnostics ?? []).Select(note => $"Note ({note.Code}): {note.Message}{Environment.NewLine}")) +
        "Apply them with: motif apply --all-pending, or add --apply to the command." + Environment.NewLine;

    internal static string RenderPassage(SourcePassageResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"{response.Source}  {response.Ref}  generation {response.Generation}");
        text.AppendLine("Approved state: " + response.ApprovedState);
        foreach (var place in response.Places) text.AppendLine($"{place.Anchor}  {place.Surface}  {place.State}");
        if (response.NextCursor is not null) text.AppendLine($"Next cursor: {response.NextCursor}");
        return text.ToString();
    }

    private static void More(StringBuilder text, string? nextCursor, int shown, int total, string noun)
    {
        if (nextCursor is not null) text.AppendLine($"Showing {shown:N0} of {total:N0} {noun}. Next page: --cursor {nextCursor}");
    }

    private static string Row(SourceSummary source) =>
        $"{(source.Id.Length > 0 ? source.Id : source.ItemId is { Length: > 0 } itemId ? $"(no id: {itemId})" : "(no id)")}  {source.Name}  [{source.Status}]  {Or(source.Context, "no Context")}" +
        (source.Error is null ? "" : $"  ERROR: {source.Error}");

    private static string Or(string? value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;
}
