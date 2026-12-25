using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Cli;

/// <summary>Reads <c>--cost-top</c> and trims a Trial report's parse-cost rows to it.</summary>
internal static class TrialCostCli
{
    internal const string Problem = "--cost-top takes a whole number of words, 0 or more.";

    /// <summary>The number of increase rows to show: <c>--cost-top</c>, or 20 when absent; false when it is not a number.</summary>
    internal static bool TryRead(IReadOnlyDictionary<string, string> flags, out int top) =>
        TryRead(flags.GetValueOrDefault("cost-top"), out top);

    /// <summary>The number of increase rows to show from a raw <c>--cost-top</c> value, or 20 when absent.</summary>
    internal static bool TryRead(string? text, out int top)
    {
        top = ParseCostSummary.DefaultTop;
        return text is null || int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out top);
    }

    /// <summary>The outcome with its report's parse-cost rows cut to the <paramref name="top"/> largest increases.</summary>
    internal static CommandOutcome<TrialReviewResult> Apply(CommandOutcome<TrialReviewResult> outcome, int top) =>
        outcome.Map(result => result is AvailableTrialResult { Report.Summary.ParseCost: { } cost } available
            ? available with { Report = available.Report with { Summary = available.Report.Summary with { ParseCost = cost.WithTop(top) } } }
            : result);
}
