using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public sealed class FailureEnvelopeTests
{
    [Fact]
    public void CancelledUsesTheNonRetryableCommandExitCode()
    {
        Assert.Equal(2, FailureEnvelope.ExitCodeFor(FailureReason.Cancelled));
    }

    [Theory]
    [InlineData(FailureReason.Busy, true)]
    [InlineData(FailureReason.InvalidArgument, false)]
    [InlineData(FailureReason.NotFound, false)]
    [InlineData(FailureReason.Refused, false)]
    [InlineData(FailureReason.Cancelled, false)]
    [InlineData(FailureReason.StoppedByBudget, false)]
    [InlineData(FailureReason.StoreInconsistent, false)]
    public void RetrySafeIsTrueOnlyForBusyFailures(FailureReason reason, bool expected)
    {
        var envelope = new FailureEnvelope(reason, "Message.", code: "some.code");

        Assert.Equal(expected, envelope.RetrySafe);
        Assert.Equal(expected, FailureEnvelope.IsRetrySafe(reason));
        var node = ProjectionJson.ToNode(envelope)!.AsObject();
        Assert.Equal(expected, node["retrySafe"]!.GetValue<bool>());
    }

    [Fact]
    public void JobIdRoundTripsWhenPresentAndIsOmittedWhenAbsent()
    {
        var explicitEnvelope = new FailureEnvelope(FailureReason.Busy, "Timed out.", code: "job.wait-timeout",
            jobId: "job/123");
        var explicitJson = ProjectionJson.Serialize(explicitEnvelope);
        var explicitNode = System.Text.Json.Nodes.JsonNode.Parse(explicitJson)!.AsObject();
        Assert.Equal("job/123", explicitNode["jobId"]!.GetValue<string>());
        Assert.Equal("job/123", ProjectionJson.Deserialize<FailureEnvelope>(explicitJson)!.JobId);

        var fromDetail = new FailureEnvelope(FailureReason.Busy, "Timed out.",
            new Dictionary<string, string> { ["jobId"] = "job/from-detail" }, code: "job.wait-timeout");
        var detailNode = System.Text.Json.Nodes.JsonNode.Parse(ProjectionJson.Serialize(fromDetail))!.AsObject();
        Assert.Equal("job/from-detail", detailNode["jobId"]!.GetValue<string>());

        var withoutJob = new FailureEnvelope(FailureReason.Busy, "Locked.", code: "project.busy");
        var withoutNode = System.Text.Json.Nodes.JsonNode.Parse(ProjectionJson.Serialize(withoutJob))!.AsObject();
        Assert.False(withoutNode.ContainsKey("jobId"));
    }
}
