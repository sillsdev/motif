using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SIL.Motif.Host.Output;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>A tool result carries the human lines its call raised, as <c>notices</c> in its structured content.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class RaisedNoticesTests
{
    [Fact]
    public void NoticesRaisedDuringACallAreListedInTheStructuredResultWithoutAKindPrefix()
    {
        using var scope = InvocationOutput.Begin(null, NoticeMode.Collect);
        InvocationOutput.Notice(NoticeKinds.Warning, "warning: the runner is slow");
        var result = new CallToolResult
        {
            StructuredContent = JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = true }),
            Content = [new TextContentBlock { Text = "done" }],
        };

        var applied = RaisedNotices.Apply(scope.Notices, result);

        var notice = JsonNode.Parse(applied.StructuredContent!.Value.GetRawText())!["notices"]![0]!;
        Assert.Equal("warning", (string)notice["kind"]!);
        Assert.Equal("the runner is slow", (string)notice["text"]!);
    }

    [Fact]
    public void AResultWithNoStructuredObjectCarriesTheNoticesAsTextBlocks()
    {
        var notices = new[] { new InvocationNotice(NoticeKinds.Info, "kept for later") };
        var applied = RaisedNotices.Apply(notices, new CallToolResult { Content = [new TextContentBlock { Text = "x" }] });
        Assert.Contains(applied.Content.OfType<TextContentBlock>(), block => block.Text == "kept for later");
    }

    [Fact]
    public void TwoCallsInOneProcessEachGetTheirOwnNotices()
    {
        IReadOnlyList<InvocationNotice> first, second;
        using (var one = InvocationOutput.Begin(null, NoticeMode.Collect))
        {
            Assert.True(InvocationOutput.FirstInScope("k"));
            InvocationOutput.Notice(NoticeKinds.Warning, "a");
            first = one.Notices;
        }
        using (var two = InvocationOutput.Begin(null, NoticeMode.Collect))
        {
            Assert.True(InvocationOutput.FirstInScope("k"));
            Assert.False(InvocationOutput.FirstInScope("k"));
            second = two.Notices;
        }
        Assert.Single(first);
        Assert.Empty(second);
    }
}
