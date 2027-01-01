using System.Globalization;
using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Cli;

/// <summary>Turns the flags of <c>proposal trial</c> into its request; every combination rule lives in the shared read.</summary>
internal static class TrialCli
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "project", "job", "report", "latest", "limit", "out", "select", "refresh-report", "expect-loss", "expect-declared-sets",
        "expect-capped", "expect-gold-doubled", "expect-open", "expect-work", "expect-split-listed", "expect-lost-reading", "force",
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
        foreach (var name in new[] { "job", "report", "out", "select", "expect-loss", "expect-declared-sets",
                     "expect-gold-doubled", "expect-open", "expect-work", "expect-split-listed", "expect-lost-reading", "expect-capped", "limit" })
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
        return new ProposalTrialRequest(project, proposal, flags.GetValueOrDefault("job"), flags.GetValueOrDefault("report"),
            flags.ContainsKey("latest"), limit, flags.GetValueOrDefault("out"), flags.GetValueOrDefault("select"),
            flags.ContainsKey("refresh-report"), flags.GetValueOrDefault("expect-loss"), flags.GetValueOrDefault("expect-declared-sets"),
            flags.GetValueOrDefault("expect-gold-doubled"),
            flags.TryGetValue("force", out var forceValue) && !string.Equals(forceValue, "false", StringComparison.OrdinalIgnoreCase),
            flags.GetValueOrDefault("expect-capped"), flags.GetValueOrDefault("expect-open"),
            flags.GetValueOrDefault("expect-work"), flags.GetValueOrDefault("expect-lost-reading"),
            flags.GetValueOrDefault("expect-split-listed"));
    }
}
