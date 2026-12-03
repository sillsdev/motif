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
    public async Task TrialExportReturnsTheSameBoundedReceiptThroughCliAndMcp()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var receipt = fixture.CreateInterruptedTrialExport();
        var root = Path.Combine(fixture.Root, "worker");
        Directory.CreateDirectory(root);
        using var managed = PrivateManagedRoot.Use(root);
        var managedRoot = RunnerOptions.ResolveRoot();
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(fixture.ProjectKey, fixture.Project, DateTimeOffset.UtcNow);
        var context = new ServerContext(fixture.Project, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);
        var args = new Dictionary<string, JsonElement>
        {
            ["project"] = JsonSerializer.SerializeToElement(fixture.Project),
            ["job_id"] = JsonSerializer.SerializeToElement(receipt.JobId),
        };
        var mcp = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
            "motif_proposal_trial_export", args, CancellationToken.None);
        Assert.NotEqual(true, mcp.IsError);
        var cli = await CliProcess.RunAsync(managedRoot, null, false,
            "proposal", "trial", "export", receipt.JobId, "--project", fixture.Project, "--json");
        Assert.True(cli.ExitCode == 0, cli.Error);
        using var json = JsonDocument.Parse(cli.Output);
        var cliReceipt = json.RootElement;
        Assert.True(JsonElement.DeepEquals(cliReceipt, mcp.StructuredContent!.Value.GetProperty("result")));
        Assert.Equal(receipt.Path, cliReceipt.GetProperty("path").GetString());
        Assert.Equal(receipt.Sha256, cliReceipt.GetProperty("sha256").GetString());
        Assert.Equal(fixture.Report, cliReceipt.GetProperty("reportId").GetString());
        Assert.NotEmpty(cliReceipt.GetProperty("reportDigest").GetString()!);
        var brief = await CliProcess.RunAsync(managedRoot, null, false,
            "proposal", "trial", "export", receipt.JobId, "--project", fixture.Project);
        Assert.True(brief.ExitCode == 0, brief.Error);
        Assert.Contains(receipt.Path, brief.Output);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(brief.Output), 1, 2000);

        args["at"] = cliReceipt.GetProperty("reportDigest").Clone();
        args["limit"] = JsonSerializer.SerializeToElement(100);
        var mcpPage = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
            "motif_proposal_trial_export", args, CancellationToken.None);
        Assert.NotEqual(true, mcpPage.IsError);
        var cliPage = await CliProcess.RunAsync(managedRoot, null, false, "proposal", "trial", "export",
            receipt.JobId, "--project", fixture.Project, "--at", args["at"].GetString()!, "--limit", "100", "--json");
        Assert.True(cliPage.ExitCode == 0, cliPage.Error);
        using var pageJson = JsonDocument.Parse(cliPage.Output);
        Assert.True(JsonElement.DeepEquals(pageJson.RootElement, mcpPage.StructuredContent!.Value.GetProperty("result")));
    }

    [Fact]
    public async Task EveryDisclosureLevelKeepsSameFactsAndReachesEveryCase()
    {
        var root = Path.Combine(Path.GetTempPath(), "motif-acceptance-machine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var managed = PrivateManagedRoot.Use(root);
            using var fixture = new ReviewAcceptanceFixture();
            var managedRoot = RunnerOptions.ResolveRoot();
            using (var machine = MachineDatabase.Open(managedRoot))
                new KnownProjectRegistry(machine).Record(fixture.ProjectKey, fixture.Project, DateTimeOffset.UtcNow);
            var context = new ServerContext(fixture.Project, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
                new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);
            async Task<JsonElement> Read(string detail, string? cursor = null)
            {
                var args = new Dictionary<string, JsonElement> {
                    ["project"] = JsonSerializer.SerializeToElement(fixture.Project), ["proposal"] = JsonSerializer.SerializeToElement(fixture.Proposal), ["action"] = JsonSerializer.SerializeToElement("read"),
                    ["report"] = JsonSerializer.SerializeToElement(fixture.Report), ["detail"] = JsonSerializer.SerializeToElement(detail) };
                if (detail == "full") args["limit"] = JsonSerializer.SerializeToElement(1);
                if (cursor is not null) args["cursor"] = JsonSerializer.SerializeToElement(cursor);
                var result = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")), "motif_trial", args, CancellationToken.None);
                Assert.NotEqual(true, result.IsError);
                return result.StructuredContent!.Value.GetProperty("result").GetProperty("report").Clone();
            }
            // Only a failures read carries the parsimony summaries; all else is level-independent.
            static System.Text.Json.Nodes.JsonNode WithoutParsimony(JsonElement summary)
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(summary.GetRawText())!.AsObject();
                node.Remove("parsimony");
                return node;
            }
            var summary = await Read("summary");
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(WithoutParsimony(summary.GetProperty("summary")),
                WithoutParsimony((await Read("failures")).GetProperty("summary"))));
            var keys = new List<string>();
            string? cursor = null;
            do
            {
                var report = await Read("full", cursor);
                Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(WithoutParsimony(summary.GetProperty("summary")),
                    WithoutParsimony(report.GetProperty("summary"))));
                var page = report.GetProperty("page");
                keys.AddRange(page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("caseKey").GetString()!));
                cursor = page.GetProperty("nextCursor").GetString();
            } while (cursor is not null);
            Assert.Equal(new[] { "approved", "homograph/a", "homograph/b", "incomplete", "negative", "reference", "unchanged" }, keys.Order().ToArray());
            var prefix = $"motif://projects/{Uri.EscapeDataString(fixture.ProjectKey)}/trial-reports/{Uri.EscapeDataString(fixture.Report)}";
            var resource = ReviewReportResources.Read(prefix + "/sections/wordforms?limit=1", "1.0", managedRoot);
            var content = Assert.IsType<TextResourceContents>(Assert.Single(resource.Contents));
            Assert.Single(JsonDocument.Parse(content.Text!).RootElement.GetProperty("items").EnumerateArray());
            foreach (var section in new[] { "controls", "negative-controls", "incomplete", "sampled-tokens", "paradigm-cells", "warnings", "parsimony", "evidence" })
            {
                cursor = null;
                long returned = 0;
                long? expected = null;
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    var uri = prefix + "/sections/" + section + "?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                    var response = ReviewReportResources.Read(uri, "1.0", managedRoot);
                    var page = JsonDocument.Parse(Assert.IsType<TextResourceContents>(Assert.Single(response.Contents)).Text!).RootElement;
                    returned += page.GetProperty("returned").GetInt64();
                    if (page.GetProperty("totalMatching").ValueKind == JsonValueKind.Number)
                        expected = page.GetProperty("totalMatching").GetInt64();
                    cursor = page.GetProperty("nextCursor").GetString();
                    if (cursor is not null) Assert.True(cursors.Add(cursor));
                } while (cursor is not null);
                if (expected is not null) Assert.Equal(expected.Value, returned);
            }
            foreach (var key in keys)
            foreach (var kind in new[] { "memberships", "expectations", "sources", "readings" })
            {
                cursor = null;
                long returned = 0;
                long? expected = null;
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    var uri = prefix + "/cases/" + Uri.EscapeDataString(key) + "/" + kind + "?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                    var response = ReviewReportResources.Read(uri, "1.0", managedRoot);
                    var page = JsonDocument.Parse(Assert.IsType<TextResourceContents>(Assert.Single(response.Contents)).Text!).RootElement;
                    returned += page.GetProperty("returned").GetInt64();
                    if (page.GetProperty("totalMatching").ValueKind == JsonValueKind.Number)
                        expected = page.GetProperty("totalMatching").GetInt64();
                    cursor = page.GetProperty("nextCursor").GetString();
                    if (cursor is not null) Assert.True(cursors.Add(cursor));
                } while (cursor is not null);
                if (expected is not null) Assert.Equal(expected.Value, returned);
            }
            var readingCount = 0;
            cursor = null;
            do
            {
                var uri = prefix + "/cases/approved/readings?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                var child = ReviewReportResources.Read(uri, "1.0", managedRoot);
                var page = JsonDocument.Parse(Assert.IsType<TextResourceContents>(Assert.Single(child.Contents)).Text!).RootElement;
                readingCount += page.GetProperty("items").GetArrayLength();
                cursor = page.GetProperty("nextCursor").GetString();
            } while (cursor is not null);
            Assert.True(readingCount >= 3);
            var args = new Dictionary<string, JsonElement> {
                ["project"] = JsonSerializer.SerializeToElement(fixture.Project), ["proposal"] = JsonSerializer.SerializeToElement(fixture.Proposal),
                ["report"] = JsonSerializer.SerializeToElement(fixture.Report), ["detail"] = JsonSerializer.SerializeToElement("full"),
                ["case"] = JsonSerializer.SerializeToElement("approved"), ["section"] = JsonSerializer.SerializeToElement("readings"),
                ["side"] = JsonSerializer.SerializeToElement("before"), ["limit"] = JsonSerializer.SerializeToElement(1),
                ["action"] = JsonSerializer.SerializeToElement("read") };
            var first = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")), "motif_trial", args, CancellationToken.None);
            Assert.NotEqual(true, first.IsError);
            var next = first.StructuredContent!.Value.GetProperty("result").GetProperty("report").GetProperty("page").GetProperty("nextCursor").GetString();
            Assert.NotNull(next);
            args["cursor"] = JsonSerializer.SerializeToElement(next);
            args["side"] = JsonSerializer.SerializeToElement("after");
            var invalid = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")), "motif_trial", args, CancellationToken.None);
            Assert.True(invalid.IsError);
            Assert.Equal("paging.invalid", invalid.StructuredContent!.Value.GetProperty("code").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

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
        var outputs = new[] { TryWordSummary.Concise(trace).ToJsonString(),
            ProjectionJson.Serialize(StandaloneTraceProjection.From(trace)),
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
