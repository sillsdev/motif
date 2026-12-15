using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A verb that upgraded a store on the way says so on standard error and, under --json, in its result.</summary>
public sealed class StoreUpgradeReportTests
{
    private static readonly StoreUpgradeNotice Notice = new("/p/a.motif.db", 62, 79, "/p/a.motif-backups/pre-upgrade-schema62-x",
        "/p/a.motif-backups/pre-upgrade-schema62-x/motif-backup.json",
        new Dictionary<string, long> { ["Baselines"] = 3, ["Jobs"] = 0, ["Assessments"] = 12 });

    [Fact]
    public void AnUpgradeAddsOneStandardErrorLineWithTheBackupAndTheNonEmptyDroppedKinds()
    {
        var error = new StringWriter();
        using var notices = InvocationOutput.Begin(error, NoticeMode.Text);

        var result = StoreUpgradeReport.Apply([Notice], new CommandResult(0, "text\n"), asJson: false);

        Assert.Equal("text\n", result.Output);
        Assert.Equal("Upgraded store schema 62 -> 79; backup: /p/a.motif-backups/pre-upgrade-schema62-x; " +
            "dropped: Assessments (12), Baselines (3); rebuild: the Baseline: motif baseline capture --project <fwdata>; " +
            "Assessments and parser results: motif assess <fwdata>" + Environment.NewLine, error.ToString());
    }

    [Fact]
    public void ARefusedResultStillReportsTheUpgradeOnStandardErrorAndKeepsItsExitCodeAndOutput()
    {
        var error = new StringWriter();
        using var notices = InvocationOutput.Begin(error, NoticeMode.Text);
        var refused = new CommandResult(2, "per-row results\n");

        var result = StoreUpgradeReport.Apply([Notice], refused, asJson: true);

        Assert.Equal(refused, result);
        Assert.StartsWith("Upgraded store schema 62 -> 79", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void UnderJsonTheResultCarriesAnUpgradeObjectAndStdoutStaysOneDocument()
    {
        using var notices = InvocationOutput.Begin(null, NoticeMode.Collect);
        var result = StoreUpgradeReport.Apply([Notice], new CommandResult(0, "{\"words\":[]}"), asJson: true);

        var document = JsonNode.Parse(result.Output)!.AsObject();
        Assert.NotNull(document["words"]);
        var upgrade = document["upgrade"]!.AsObject();
        Assert.Equal(62, (int)upgrade["fromSchema"]!);
        Assert.Equal("/p/a.motif-backups/pre-upgrade-schema62-x", (string)upgrade["backupPath"]!);
        Assert.Equal(12, (long)upgrade["dropped"]!["Assessments"]!);
        Assert.Contains("a backup is at", (string)upgrade["message"]!);
        Assert.Equal("motif baseline capture --project <fwdata>", (string)upgrade["rebuild"]![0]!["command"]!);
        Assert.Contains("the Baseline: run `motif baseline capture --project <fwdata>`", (string)upgrade["message"]!);
    }

    [Fact]
    public void AKeptBaselineIsListedAsKeptAndNotAsDropped()
    {
        var notice = new StoreUpgradeNotice("/p/a.motif.db", 79, 80, null, null,
            new Dictionary<string, long> { ["Jobs"] = 2 }, KeptCounts: new Dictionary<string, long> { ["Baselines"] = 1 });

        var line = StoreUpgradeReport.Line(notice);

        Assert.Contains("dropped: Jobs (2)", line, StringComparison.Ordinal);
        Assert.EndsWith("; kept: Baselines (1)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("motif baseline capture", line, StringComparison.Ordinal);
    }

    [Fact]
    public void NoUpgradeChangesNothing()
    {
        var error = new StringWriter();
        using var notices = InvocationOutput.Begin(error, NoticeMode.Text);
        var original = new CommandResult(0, "{\"a\":1}");

        Assert.Same(original, StoreUpgradeReport.Apply([], original, asJson: true));
        Assert.Empty(error.ToString());
    }
}
