using SIL.Motif.Host;
using System;
using System.Linq;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads the Texts of the current Baseline, a page at a time.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Limit">The most Texts to return, from 1 to 200. Leave it out and the page fills the 8 KB read budget and names the total.</param>
/// <param name="Cursor">The previous page's nextCursor, or null for the first page.</param>
public sealed record TextInventoryRequest(string ProjectPath, int? Limit = null, string? Cursor = null);

/// <summary>
/// One Text available to add to a Selection. <see cref="Id"/> is the Text's own GUID and the only thing a
/// caller may match it by (CODING_STANDARDS.md rule 12); <see cref="Title"/> is display text only.
/// </summary>
public sealed record TextChoiceSummary(
    Guid Id,
    string Title,
    int WordCount = 0,
    int InterlinearizedWordCount = 0,
    int OccurrenceCount = 0,
    int InterlinearizedOccurrenceCount = 0)
{
    public double InterlinearizationPercent { get; init; }
    public double WordCoveragePercent => WordCount == 0 ? 0 : 100d * InterlinearizedWordCount / WordCount;
    public double OccurrenceCoveragePercent => OccurrenceCount == 0 ? 0 : 100d * InterlinearizedOccurrenceCount / OccurrenceCount;
}

/// <summary>A Text Motif wrote itself: it can be named by its id and read, and no count includes it.</summary>
public sealed record UncountedText(Guid Id, string Title);

/// <summary>The Texts that are not evidence.</summary>
/// <param name="Total">How many the Baseline holds.</param>
/// <param name="Texts">The first of them by title.</param>
/// <param name="Reason">Why they are not counted.</param>
public sealed record UncountedTexts(int Total, IReadOnlyList<UncountedText> Texts, string Reason);

/// <summary>The current Baseline's Texts.</summary>
/// <param name="Texts">The Texts available for Selection.</param>
/// <param name="HasBaseline">True for every response; a project with no Baseline gets a refusal instead.</param>
public sealed record TextInventoryResponse(IReadOnlyList<TextChoiceSummary> Texts, bool HasBaseline)
{
    /// <summary>How many Texts the Baseline holds, so a page that stops at the budget says how many it leaves.</summary>
    public int Total { get; init; }

    /// <summary>The Texts of the Genre "Motif", which are in no count and not among the Texts above; null when none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UncountedTexts? NotCounted { get; init; }

    /// <summary>What a person should repair before relying on the Texts; null when nothing.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>The cursor for the next page, or null at the end.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }
}

/// <summary>Lists captured Text identities, titles and counts for the Selection editor.</summary>
public static class TextInventoryQuery
{
    private const int NamedUncountedTexts = 20;

    private const string NoBaselineReason = "The project has no Baseline yet, so it has no Texts to list.";

    public static CommandOutcome<TextInventoryResponse> Query(TextInventoryRequest request) =>
        ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<TextInventoryResponse>.Refused(BaselineMissingRefusal.ForProject(request.ProjectPath, NoBaselineReason)),
            (database, project) =>
        {
            var current = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
            if (current is null)
                return CommandOutcome<TextInventoryResponse>.Refused(BaselineMissingRefusal.ForProject(request.ProjectPath, NoBaselineReason));
            var texts = current.Summary.Texts.Select(text => new TextChoiceSummary(text.TextId, text.Title,
                text.WordCount, text.InterlinearizedWordCount, text.OccurrenceCount, text.InterlinearizedOccurrenceCount)
            {
                InterlinearizationPercent = text.WordCount == 0 ? 0 : 100d * text.InterlinearizedWordCount / text.WordCount,
            }).OrderByDescending(choice => choice.WordCoveragePercent)
                .ThenBy(choice => choice.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(choice => choice.Id).ToArray();
            var uncounted = current.Summary.UncountedTexts is not { Count: > 0 } apart ? null : new UncountedTexts(
                apart.Count, [.. apart.OrderBy(text => text.Title, StringComparer.Ordinal).ThenBy(text => text.TextId)
                    .Take(NamedUncountedTexts).Select(text => new UncountedText(text.TextId, text.Title))],
                "Motif wrote these Texts (Genre \"Motif\"), so no count includes them.");
            var warnings = LostGenreWarnings.Of(current.Summary);
            return ReadPaging.Fit(request.Limit, request.Cursor, (offset, rows) =>
            {
                var page = texts.Skip(offset).Take(rows).ToArray();
                return new TextInventoryResponse(page, HasBaseline: true)
                    { Total = texts.Length, NotCounted = uncounted, Warnings = warnings,
                        NextCursor = ResultPaging.NextCursor(offset, page.Length, texts.Length) };
            });
        });
}
