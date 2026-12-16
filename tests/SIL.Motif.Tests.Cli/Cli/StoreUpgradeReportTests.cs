using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A verb that upgraded a store on the way says so on standard error and, under --json, in its result.</summary>
public sealed class StoreUpgradeReportTests
{
    private static readonly StoreUpgradeNotice Notice = new("/p/a.motif.db", 62, 92, null, null,
        new Dictionary<string, long> { ["Baselines"] = 3 },
        KeptCounts: new Dictionary<string, long> { ["Proposals"] = 4, ["Receipts"] = 2 });

    [Fact]
    public void AnUpgradeAddsOneStandardErrorLineSayingWhatWasKept()
    {
        var error = new StringWriter();
        using var notices = InvocationOutput.Begin(error, NoticeMode.Text);

        var result = StoreUpgradeReport.Apply([Notice], new CommandResult(0, "text\n"), asJson: false);

        Assert.Equal("text\n", result.Output);
        Assert.Equal("Motif store upgraded: kept 4 Proposals and 2 Receipts; dropped what Motif rebuilds as needed: Baselines (3)." +
            Environment.NewLine, error.ToString());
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
        Assert.Equal(4, (long)upgrade["kept"]!["Proposals"]!);
        Assert.Contains("kept 4 Proposals and 2 Receipts", (string)upgrade["message"]!);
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
