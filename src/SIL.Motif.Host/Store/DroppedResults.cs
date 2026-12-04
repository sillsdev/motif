using System.Text.Json;

namespace SIL.Motif.Host.Store;

/// <summary>One kind of computed result a store upgrade dropped, and the command that makes it again.</summary>
/// <param name="What">The result in plain words, such as the Baseline.</param>
/// <param name="Rows">The rows dropped across the tables that make it up.</param>
/// <param name="Command">The command that rebuilds it, or null when Motif rebuilds it on the next read.</param>
public sealed record DroppedResult(string What, long Rows, string? Command);

/// <summary>Says, for the tables an upgrade drops, what each computed result is and how to get it back.</summary>
public static class DroppedResults
{
    /// <summary>The command that captures a Baseline.</summary>
    public const string BaselineCaptureCommand = "motif baseline capture --project <fwdata>";

    private sealed record Group(string What, string? Command, Func<string, bool> Owns);

    private static readonly Group[] Groups =
    [
        new("the Baseline", BaselineCaptureCommand, table => table.StartsWith("Baseline", StringComparison.Ordinal) || table is "ProgressState" or "ProgressTexts"),
        new("Assessments and parser results", "motif assess <fwdata>", table =>
            table.StartsWith("Assess", StringComparison.Ordinal) || table.StartsWith("PhonologyAssessment", StringComparison.Ordinal) ||
            table.StartsWith("GrammarCoverage", StringComparison.Ordinal) ||
            table is "ActiveParse" or "BeforeAssessmentBinding" or "ParsedAnalyses" or "ParserRefusals"),
        new("grammar check results", "motif grammar check --project <fwdata>", table => table == "GrammarChecks"),
        new("Parsimony reports", "motif parsimony --project <fwdata>", table =>
            table.StartsWith("Parsimony", StringComparison.Ordinal) || table == "CurrentParsimonyBundles"),
        new("the Corpus index", "motif corpus-reindex --project <fwdata>", table => table.StartsWith("IndexedCorpus", StringComparison.Ordinal)),
        new("the Source index", BaselineCaptureCommand, table => table.StartsWith("Source", StringComparison.Ordinal)),
        new("Jobs, which stay in the backup only: every Trial must be rerun", "motif trial --project <fwdata> <proposalId>",
            table => table is "Jobs" or "JobPayloads"),
        new("Difference summaries of undecided Proposals", "motif trial --project <fwdata> <proposalId>",
            table => table.StartsWith("ProposalDifference", StringComparison.Ordinal)),
    ];

    /// <summary>The dropped tables that held rows, grouped by the result they made, with the command for each.</summary>
    public static IReadOnlyList<DroppedResult> For(IReadOnlyDictionary<string, long> droppedCounts)
    {
        var results = new List<DroppedResult>();
        long other = 0;
        foreach (var group in Groups)
        {
            var rows = droppedCounts.Where(pair => pair.Value > 0 && group.Owns(pair.Key)).Sum(pair => pair.Value);
            if (rows > 0) results.Add(new DroppedResult(group.What, rows, group.Command));
        }
        foreach (var pair in droppedCounts)
            if (pair.Value > 0 && !Groups.Any(group => group.Owns(pair.Key))) other += pair.Value;
        if (other > 0) results.Add(new DroppedResult("other recomputed results", other, null));
        return results;
    }

    /// <summary>
    /// When the last store upgrade dropped a Baseline, the day it did; otherwise null. Read from the upgrade report
    /// beside the store, so a project that never had a Baseline gets no such note.
    /// </summary>
    public static DateTimeOffset? BaselineDroppedOn(string storePath)
    {
        var report = storePath + ".upgrade.json";
        try
        {
            if (!File.Exists(report)) return null;
            var upgrade = JsonSerializer.Deserialize<MotifStoreUpgrade.Report>(File.ReadAllText(report));
            if (upgrade?.DroppedCounts is not { } counts ||
                !counts.Any(pair => pair.Value > 0 && pair.Key.StartsWith("Baseline", StringComparison.Ordinal))) return null;
            return upgrade.UpgradedUtc ?? File.GetLastWriteTimeUtc(report);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
