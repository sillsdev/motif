using System.Globalization;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The largest open sized issue not already resolved by the current Proposal.</summary>
/// <param name="Id">The issue's display id, such as <c>BI-12</c>.</param>
/// <param name="Size">Its stored size in running words.</param>
/// <param name="Title">Its title.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LargestOpenIssue(
    [property: JsonRequired] string Id,
    [property: JsonRequired] long Size,
    [property: JsonRequired] string Title);

/// <summary>A finished open Draft that could join the current Proposal.</summary>
/// <param name="DraftName">The Draft's name.</param>
/// <param name="ProposalId">The Draft's Proposal id.</param>
/// <param name="Label">The Draft's short description.</param>
/// <param name="OperationCount">How many operations the Draft holds.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinishedDraftSummary(
    [property: JsonRequired] string DraftName,
    [property: JsonRequired] string ProposalId,
    [property: JsonRequired] string Label,
    [property: JsonRequired] int OperationCount);

/// <summary>
/// Guidance-only context shown at Trial and Finalize: the running words this Proposal changes,
/// the largest open issue not already resolved by it, and finished Drafts that could join it.
/// Guidance only: never blocks or requires a reason.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SizeGuidance
{
    private const int MaxNamedDrafts = 5;

    /// <summary>Running words this Proposal changes, or null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RunningWordsChanged { get; init; }

    /// <summary>Where <see cref="RunningWordsChanged"/> came from: <c>trial</c> or <c>issue</c>; null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RunningWordsFrom { get; init; }

    /// <summary>The largest open sized issue not already resolved by this Proposal, or null when none exists.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LargestOpenIssue? LargestOpenIssue { get; init; }

    /// <summary>Other open Drafts ready to finalize (non-empty, labelled, with a Rationale) that could join this Proposal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FinishedDraftSummary>? FinishedDrafts { get; init; }

    /// <summary>True when at least one piece of guidance is present.</summary>
    [JsonIgnore]
    public bool HasAny =>
        RunningWordsChanged is not null ||
        LargestOpenIssue is not null ||
        FinishedDrafts is { Count: > 0 };

    /// <summary>Renders the guidance as one concise line, or null when empty.</summary>
    public string? ToLine()
    {
        if (!HasAny) return null;
        var parts = new List<string>(3);
        if (RunningWordsChanged is { } words)
        {
            var noun = words == 1 ? "running word" : "running words";
            var source = RunningWordsFrom == "issue" ? " (from issue)" : "";
            parts.Add($"{words.ToString(CultureInfo.InvariantCulture)} {noun} changed{source}");
        }
        else
        {
            parts.Add("running words changed unknown");
        }

        if (LargestOpenIssue is { } largest)
            parts.Add($"largest open {largest.Id} ({largest.Size.ToString(CultureInfo.InvariantCulture)})");

        if (FinishedDrafts is { Count: > 0 } drafts)
        {
            var shown = string.Join(", ", drafts.Take(MaxNamedDrafts).Select(d => d.DraftName));
            var extra = drafts.Count > MaxNamedDrafts
                ? $" and {(drafts.Count - MaxNamedDrafts).ToString(CultureInfo.InvariantCulture)} more"
                : "";
            var label = drafts.Count == 1 ? "finished draft" : "finished drafts";
            parts.Add($"{label}: {shown}{extra}");
        }

        return string.Join("; ", parts);
    }
}
