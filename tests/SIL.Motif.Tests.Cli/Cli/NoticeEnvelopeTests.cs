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
    public void ANoticeJoinsTheFailureEnvelopeOnStandardErrorBeforeTheResult()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        NoticeEnvelope.Write(output, error, "{\"a\":1}", "{\"ok\":false}", One, _ => Assert.Fail("logged"));

        Assert.Equal("waiting", (string)JsonNode.Parse(error.ToString())!["notices"]![0]!["text"]!);
        Assert.DoesNotContain("notices", output.ToString());
    }
}
