using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Bounds a Trial report read for the CLI and MCP surfaces, so the size of a read follows its request and not the Trial.
/// The saved report keeps everything. Only when the caller names a limit, word or flag do the word lists stop at that many
/// words with a count of the rest, and the constant provenance (checkpoint and parsimony pairs, per-measure parsimony)
/// ride only a <c>failures</c> read; a read with none of them returns whole lists.
/// </summary>
public static class TrialReadBounds
{
    /// <summary>Words a bounded list names when the caller gives no limit.</summary>
    public const int DefaultTopWords = 5;

    /// <summary>Words a regression group names, however high the limit: each carries its analyses before and after.</summary>
    public const int MaxRegressionWords = 3;

    /// <summary>True when the caller asked for a bounded read: an explicit limit, word or flag.</summary>
    public static bool Requested(ReviewReadRequest? request) =>
        request is not null && (request.Limit.HasValue || request.Word is not null || request.Flag.HasValue);

    /// <summary>The request an MCP read is bounded by: its own limit, word or flag, else the MCP default limit.</summary>
    public static ReviewReadRequest McpDefault(ReviewReadRequest request) =>
        request.Latest || Requested(request) ? request : request with { Limit = DefaultTopWords };

    /// <summary>
    /// Returns <paramref name="read"/> with its word lists and constant parts bounded for <paramref name="request"/>, or
    /// unchanged when the request gives no limit, word or flag: totals and whole lists are never cut unasked.
    /// </summary>
    public static CommandOutcome<TrialReviewResult> Apply(CommandOutcome<TrialReviewResult> read, ReviewReadRequest? request = null)
    {
        if (!Requested(request) || !read.Succeeded || read.Value is not AvailableTrialResult result) return read;
        var top = request!.Limit ?? DefaultTopWords;
        var report = result.Report with
        {
            Gate = Gate(result.Report.Gate, top),
            Losses = Losses(result.Report.Losses, top),
            Regressions = Regressions(result.Report.Regressions, Math.Min(top, MaxRegressionWords)),
        };
        if (report.Detail != DetailLevel.Failures)
            report = report with
            {
                Pins = report.Pins with { Checkpoints = [], ParsimonyPairs = [] },
                Summary = report.Summary with { Parsimony = [] },
            };
        return CommandOutcome<TrialReviewResult>.Success(result with { Report = report, Gate = Gate(result.Gate, top) });
    }

    private static TrialGate? Gate(TrialGate? gate, int top)
    {
        if (gate is null) return null;
        var omitted = Math.Max(0, gate.ExpectedLosses.Count - top) + Math.Max(0, gate.UnexpectedLosses.Count - top) +
            Math.Max(0, gate.StoppedWords.Count - top);
        return gate with
        {
            ExpectedLosses = gate.ExpectedLosses.Take(top).ToArray(),
            UnexpectedLosses = gate.UnexpectedLosses.Take(top).ToArray(),
            StoppedWords = gate.StoppedWords.Take(top).ToArray(),
            OmittedWords = omitted == 0 ? gate.OmittedWords : omitted,
        };
    }

    private static TrialLosses? Losses(TrialLosses? losses, int top)
    {
        if (losses is null) return null;
        var omitted = Math.Max(0, losses.NewNoParseWords.Count - top) + Math.Max(0, losses.NewApprovedLossWords.Count - top);
        return losses with
        {
            NewNoParseWords = losses.NewNoParseWords.Take(top).ToArray(),
            NewApprovedLossWords = losses.NewApprovedLossWords.Take(top).ToArray(),
            OmittedWords = omitted == 0 ? losses.OmittedWords : omitted,
        };
    }

    private static TrialRegressions? Regressions(TrialRegressions? regressions, int top) => regressions is null ? null :
        regressions with
        {
            Groups = regressions.Groups.Select(group => group with
            {
                Words = group.Words.Take(top).Select(word => word with
                {
                    BeforeReadings = null, AfterReadings = null, TraceBaseline = null, TraceTrial = null, TouchedBy = null,
                }).ToArray(),
                Remaining = group.Remaining + Math.Max(0, group.Words.Count - top),
            }).ToArray(),
        };
}
