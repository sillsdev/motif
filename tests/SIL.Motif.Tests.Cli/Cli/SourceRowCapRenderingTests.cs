using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A Source whose Context ranges alone pass the 8 KB read budget is cut to fit, counted, and the text renderers say what was left out (#1515).</summary>
public sealed class SourceRowCapRenderingTests
{
    private static SourceSummary HugeContext() => new("PTX", "Paratext", "paratext", "Active", "English", "GEN 1-50",
        [.. Enumerable.Range(0, 2000).Select(index => new SourceContextRange("B" + index.ToString("D3"), "1-" + index))], "folder", null);

    [Fact]
    public void ContextRangesOverTheBudgetAreCutCountedAndTheTextSaysSo()
    {
        var page = new SourceListResponse([HugeContext()]) { Total = 1 };
        Assert.True(ReadBudget.EmittedBytes(page) > ReadBudget.Bytes);
        var cut = ReadBudget.CutRow(page, ReadBudget.EnvelopeReserve, rowCut => page.Cut(rowCut, "Read the row whole: source list --limit 1."));
        Assert.True(ReadBudget.EmittedBytes(cut) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes);
        Assert.True(cut.NotShown!["contextRanges"] > 0);
        Assert.Contains("--limit 1", cut.NextStep);
        var text = SourceTextRenderer.RenderList(cut);
        Assert.Contains("Left out to keep the row within the read budget", text);
        Assert.Contains("of contextRanges", text);
        Assert.Contains("Read the row whole", text);
    }

    [Fact]
    public void ShowRendersTheLeftOutLineAndTheNextStep()
    {
        var page = new SourceShowResponse(HugeContext(), 50);
        var cut = ReadBudget.CutRow(page, ReadBudget.EnvelopeReserve, rowCut => page.Cut(rowCut, "Read the row whole: source show PTX --limit 1."));
        var text = SourceTextRenderer.RenderShow(cut);
        Assert.Contains("of contextRanges", text);
        Assert.Contains("source show PTX --limit 1", text);
    }
}
