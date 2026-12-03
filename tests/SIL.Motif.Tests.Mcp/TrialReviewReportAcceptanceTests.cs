using System.Text.Json;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Mcp;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class TrialReviewReportAcceptanceTests
{
    [Fact]
    public void PublicRecursiveOutputsHaveNoRawPerformanceFields()
    {
        using var payload = JsonDocument.Parse("{\"parserWork\":12345}");
        var step = new TraceStep("failure", "rule", null, null, "NoRoot", [])
        {
            FailureEvidence = new TraceFailureEvidence(null, null, "NoRoot", "available", null, null, null, null, null)
                { Payload = payload.RootElement.Clone() },
        };
        var morph = new TraceMorph(null, "word", null, "gloss", null, null, null, null, null, null)
            { RawJson = "{\"parserWork\":12345}" };
        var reading = new WordTraceReading("word", step, [], [new TraceAnalysis("a", 0, "word", "available", [morph])], [], [], []);
        var trace = new WordTraceResponse("word", false, false, "limit", 200, "rule", 123, reading)
        {
            ParserWork = 12345, ParserElapsedMs = 42, SearchStatus = "incomplete",
            DiagnosticJson = "{\"nested\":{\"parserWork\":12345}}",
            Effort = [new TraceEffort("rule", 1, 2, 3, 4, 5, 6, 7) { Work = 12345 }],
        };
        var outputs = new[] { ProjectionJson.Serialize(StandaloneTraceProjection.From(trace)),
            ProjectionJson.Serialize(StandaloneTraceProjection.From(trace with { Lowercase = trace })) };
        foreach (var output in outputs)
        {
            using var document = JsonDocument.Parse(output);
            Check(document.RootElement);
        }

        static void Check(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                {
                    Assert.DoesNotContain(property.Name, new[] { "parserWork", "elapsedMs", "selfMs", "diagnosticJson", "rawJson" }, StringComparer.OrdinalIgnoreCase);
                    Check(property.Value);
                }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var child in element.EnumerateArray()) Check(child);
            else if (element.ValueKind == JsonValueKind.Number) Assert.NotEqual("12345", element.GetRawText());
        }
    }

    [Fact]
    public void ThereIsNoParityVerdictOrApplyTool()
    {
        var names = MotifMcpServer.Expose(ToolProfile.Load("full")).Select(item => item.Tool.Name).ToArray();
        Assert.DoesNotContain(names, name => name.Contains("apply", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, name => name.Contains("parity", StringComparison.OrdinalIgnoreCase));
    }
}
