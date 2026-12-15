using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Host.Output;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Where a --json call's notices go: into the one document it wrote, else into a log, never standard error.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class NoticeEnvelopeTests
{
    private static readonly InvocationNotice[] One = [new(NoticeKinds.Wait, "waiting")];

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("id-1\nid-2\n")]
    [InlineData("")]
    public void ResultsThatAreNotOneObjectSendTheNoticesToTheLogAndLeaveStandardErrorEmpty(string stdout)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var logged = new List<string>();

        NoticeEnvelope.Write(output, error, stdout, "", One, logged.Add);

        Assert.Equal(stdout, output.ToString());
        Assert.Equal("", error.ToString());
        Assert.Equal(["wait: waiting"], logged);
    }

    [Fact]
    public void AScopeSuppliesStandardInputToItsCallAndTheInnermostScopeWins()
    {
        using var outer = InvocationOutput.Begin(null, NoticeMode.Collect, new MemoryStream("outer"u8.ToArray()));
        using (InvocationOutput.Begin(null, NoticeMode.Collect, new MemoryStream("inner"u8.ToArray())))
            Assert.Equal("inner", InvocationInput.ReadAllStdin());
        using (InvocationOutput.Begin(null, NoticeMode.Collect))
            Assert.Equal("outer", InvocationInput.ReadAllStdin());
    }

    [Fact]
    public void ANoticeJoinsTheFailureEnvelopeOnStandardErrorBeforeTheResult()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        NoticeEnvelope.Write(output, error, "{\"a\":1}", "{\"ok\":false}", One, _ => Assert.Fail("logged"));

        Assert.Equal("waiting", (string)JsonNode.Parse(error.ToString())!["notices"]![0]!["text"]!);
        Assert.DoesNotContain("notices", output.ToString());
    }

    [Fact]
    public void TextModeWritesANoticeExactlyAsRaisedAndJsonModeStripsOnlyTheKindsOwnPrefix()
    {
        var error = new StringWriter();
        using (var text = InvocationOutput.Begin(error, NoticeMode.Text))
        {
            InvocationOutput.Notice(NoticeKinds.Info, "Motif could not refresh the plugin: x");
            InvocationOutput.Notice(NoticeKinds.Warning, "warning: with its own prefix");
            InvocationOutput.Notice(NoticeKinds.Info, "Warning: kept as written");
        }
        Assert.Equal("Motif could not refresh the plugin: x\nwarning: with its own prefix\nWarning: kept as written\n",
            error.ToString().Replace("\r\n", "\n"));

        using var collected = InvocationOutput.Begin(null, NoticeMode.Collect);
        InvocationOutput.Notice(NoticeKinds.Warning, "warning: with its own prefix");
        InvocationOutput.Notice(NoticeKinds.Info, "Warning: kept as written");
        Assert.Equal(["with its own prefix", "Warning: kept as written"], collected.Notices.Select(n => n.Text));
    }
}
