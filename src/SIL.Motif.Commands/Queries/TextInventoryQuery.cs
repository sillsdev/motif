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
/// caller may match it by (AGENTS.md rule 12); <see cref="Title"/> is display text only.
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

/// <summary>The current Baseline's Texts, and whether there was a Baseline to read them from.</summary>
/// <param name="Texts">The Texts available for Selection.</param>
/// <param name="HasBaseline">
/// False when no Baseline has been captured yet. An empty <paramref name="Texts"/> means two different
/// things — nothing captured, or a Baseline holding no Texts — and a caller that cannot tell them apart
/// can only show an empty list with no way for a reader to know what to do about it.
/// </param>
public sealed record TextInventoryResponse(IReadOnlyList<TextChoiceSummary> Texts, bool HasBaseline)
{
    /// <summary>How many Texts the Baseline holds, so a page that stops at the budget says how many it leaves.</summary>
    public int Total { get; init; }

    /// <summary>The cursor for the next page, or null at the end.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }
}

/// <summary>Lists captured Text identities, titles and counts for the Selection editor.</summary>
public static class TextInventoryQuery
{
    public static CommandOutcome<TextInventoryResponse> Query(TextInventoryRequest request) =>
        ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<TextInventoryResponse>.Success(new([], false)),
            (database, project) =>
        {
            var current = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
            if (current is null)
                return CommandOutcome<TextInventoryResponse>.Success(
                    new TextInventoryResponse(Array.Empty<TextChoiceSummary>(), HasBaseline: false));
            var texts = current.Summary.Texts.Select(text => new TextChoiceSummary(text.TextId, text.Title,
                text.WordCount, text.InterlinearizedWordCount, text.OccurrenceCount, text.InterlinearizedOccurrenceCount)
            {
                InterlinearizationPercent = text.WordCount == 0 ? 0 : 100d * text.InterlinearizedWordCount / text.WordCount,
            }).OrderByDescending(choice => choice.WordCoveragePercent)
                .ThenBy(choice => choice.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(choice => choice.Id).ToArray();
            return ReadPaging.Fit(request.Limit, request.Cursor, (offset, rows) =>
            {
                var page = texts.Skip(offset).Take(rows).ToArray();
                return new TextInventoryResponse(page, HasBaseline: true)
                    { Total = texts.Length, NextCursor = ResultPaging.NextCursor(offset, page.Length, texts.Length) };
            });
        });
}
