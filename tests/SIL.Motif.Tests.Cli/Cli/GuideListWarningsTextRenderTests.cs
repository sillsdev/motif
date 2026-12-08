using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class GuideListWarningsTextRenderTests
{
    private const string Warning = "A second list named 'Grammar Guide1' (guid 1234) was left by Send/Receive; merge it in FieldWorks.";

    [Fact]
    public void GuideListTextShowsTheWarningsAfterTheRecords()
    {
        var response = new GdrListResponse(true, [new GdrSummary("a", "GDR-1", "One", "")]) { Warnings = [Warning] };

        var text = CommandTextRenderer.Render(CommandOutcome<GdrListResponse>.Success(response), asJson: false).Output;

        Assert.Contains("GDR-1  One", text, StringComparison.Ordinal);
        Assert.EndsWith("warning: " + Warning + Environment.NewLine, text, StringComparison.Ordinal);
    }

    [Fact]
    public void GuideSourceListTextShowsTheWarnings()
    {
        var response = new GuideSourceListResponse(true, [], 0, 50) { Warnings = [Warning] };

        var text = CommandTextRenderer.Render(CommandOutcome<GuideSourceListResponse>.Success(response), asJson: false).Output;

        Assert.Contains("warning: " + Warning, text, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectListTextShowsTheWarnings()
    {
        var response = new ExpectListResponse(true, [], 0, 50, []) { Warnings = [Warning] };

        var text = CommandTextRenderer.Render(CommandOutcome<ExpectListResponse>.Success(response), asJson: false).Output;

        Assert.Contains("warning: " + Warning, text, StringComparison.Ordinal);
    }

    [Fact]
    public void SourceListTextShowsTheWarnings()
    {
        var response = new SourceListResponse([]) { Warnings = [Warning] };

        var text = CommandTextRenderer.Render(CommandOutcome<SourceListResponse>.Success(response), asJson: false).Output;

        Assert.Contains("warning: " + Warning, text, StringComparison.Ordinal);
    }

    [Fact]
    public void SourceListJsonCarriesTheWarnings()
    {
        var response = new SourceListResponse([]) { Warnings = [Warning] };

        var json = CommandTextRenderer.Render(CommandOutcome<SourceListResponse>.Success(response), asJson: true).Output;

        Assert.Contains("\"warnings\"", json, StringComparison.Ordinal);
        Assert.Contains("guid 1234", json, StringComparison.Ordinal);
    }
}
