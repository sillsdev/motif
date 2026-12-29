using System.Globalization;
using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Cli;

/// <summary>Turns the flags of <c>proposal trial</c> into its request; every combination rule lives in the shared read.</summary>
internal static class TrialCli
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "project", "job", "report", "latest", "limit", "out", "select", "refresh-report", "expect-loss", "expect-declared-sets",
        "expect-capped", "expect-retired", "expect-added", "max-doubled", "max-doubled-frac", "expect-gold-doubled", "expect-open", "expect-work", "expect-lost-reading", "keep-case", "write-receipt", "force",
        "json", "autonomous",
    };

    /// <summary>The request the flags name, or null with the problem.</summary>
    internal static ProposalTrialRequest? Request(string project, string proposal, IReadOnlyDictionary<string, string> flags, out string problem)
    {
        problem = string.Empty;
        if (flags.Keys.FirstOrDefault(flag => !Allowed.Contains(flag)) is { } unknown)
        {
            problem = $"--{unknown} is not a flag of proposal trial.";
            return null;
        }
        foreach (var name in new[] { "job", "report", "out", "select", "expect-loss", "expect-declared-sets", "expect-retired", "expect-added",
                     "max-doubled", "max-doubled-frac", "expect-gold-doubled", "expect-open", "expect-work", "expect-lost-reading", "expect-capped", "write-receipt", "limit" })
            if (flags.TryGetValue(name, out var value) && value is "true" or "")
            {
                problem = $"--{name} needs a value.";
                return null;
            }
        int? limit = null;
        if (flags.TryGetValue("limit", out var limitText))
        {
            if (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                problem = "--limit is from 1 to 200.";
                return null;
            }
            limit = parsed;
        }
        long? maxDoubled = null;
        if (flags.TryGetValue("max-doubled", out var countText))
        {
            if (!long.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                problem = "--max-doubled must be zero or more.";
                return null;
            }
            maxDoubled = parsed;
        }
        double? fraction = null;
        if (flags.TryGetValue("max-doubled-frac", out var fractionText))
        {
            if (!double.TryParse(fractionText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                problem = "--max-doubled-frac must be between 0 and 1.";
                return null;
            }
            fraction = parsed;
        }
        return new ProposalTrialRequest(project, proposal, flags.GetValueOrDefault("job"), flags.GetValueOrDefault("report"),
            flags.ContainsKey("latest"), limit, flags.GetValueOrDefault("out"), flags.GetValueOrDefault("select"),
            flags.ContainsKey("refresh-report"), flags.GetValueOrDefault("expect-loss"), flags.GetValueOrDefault("expect-declared-sets"),
            flags.GetValueOrDefault("expect-retired"), flags.GetValueOrDefault("expect-added"), maxDoubled, fraction,
            flags.GetValueOrDefault("expect-gold-doubled"), flags.ContainsKey("keep-case"), flags.GetValueOrDefault("write-receipt"),
            flags.TryGetValue("force", out var forceValue) && !string.Equals(forceValue, "false", StringComparison.OrdinalIgnoreCase),
            flags.GetValueOrDefault("expect-capped"), flags.GetValueOrDefault("expect-open"),
            flags.GetValueOrDefault("expect-work"), flags.GetValueOrDefault("expect-lost-reading"));
    }
}
