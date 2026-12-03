using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Mcp;

/// <summary>A Trial report read is bounded by its request, not by the size of the Trial.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class TrialReportSizeTests(ITestOutputHelper output)
{
    private const int TrialWords = 10_000;
    private const int SummaryBytes = 12 * 1024;
    private const int RowReadBytes = 16 * 1024;

    // The MCP envelope's comment flag and the parser-probe freshness differ by process, not by surface.
    private static bool Same(JsonElement mcp, JsonElement cli)
    {
        static JsonNode Clean(JsonElement element)
        {
            var node = JsonNode.Parse(element.GetRawText())!.AsObject();
            node.Remove("commentsChanged");
            node["report"]!.AsObject().Remove("freshness");
            return node;
        }
        return JsonNode.DeepEquals(Clean(mcp), Clean(cli));
    }

    [Fact]
    public async Task SummaryRowAndWordReadsStayBoundedAndAgreeAcrossCliAndMcp()
    {
        var root = Path.Combine(Path.GetTempPath(), "motif-size-machine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var managed = PrivateManagedRoot.Use(root);
            using var fixture = new ReviewAcceptanceFixture(TrialWords);
            var managedRoot = RunnerOptions.ResolveRoot();
            using (var machine = MachineDatabase.Open(managedRoot))
                new KnownProjectRegistry(machine).Record(fixture.ProjectKey, fixture.Project, DateTimeOffset.UtcNow);
            var context = new ServerContext(fixture.Project, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
                new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);
            var tools = MotifMcpServer.Expose(ToolProfile.Load("full"));

            async Task<(JsonElement Result, int Bytes)> Mcp(string tool, params (string, object)[] extra)
            {
                var args = new Dictionary<string, JsonElement> {
                    ["project"] = JsonSerializer.SerializeToElement(fixture.Project),
                    ["proposal"] = JsonSerializer.SerializeToElement(fixture.Proposal),
                    ["report"] = JsonSerializer.SerializeToElement(fixture.Report) };
                if (tool == "motif_trial") args["action"] = JsonSerializer.SerializeToElement("read");
                foreach (var (name, value) in extra) args[name] = JsonSerializer.SerializeToElement(value);
                var result = await MotifMcpServer.CallAsync(context, tools, tool, args, CancellationToken.None);
                Assert.NotEqual(true, result.IsError);
                var text = string.Concat(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text));
                var bytes = Encoding.UTF8.GetByteCount(text);
                output.WriteLine($"{tool} {string.Join(' ', extra.Select(item => item.Item1 + "=" + item.Item2))}: {bytes} bytes");
                var body = result.StructuredContent!.Value.GetProperty("result").Clone();
                foreach (var property in body.GetProperty("report").EnumerateObject())
                    output.WriteLine($"    report.{property.Name}: {property.Value.GetRawText().Length}");
                foreach (var part in new[] { "summary", "regressions", "limitations" })
                    if (body.GetProperty("report").TryGetProperty(part, out var node) && node.ValueKind == JsonValueKind.Object)
                        foreach (var inner in node.EnumerateObject())
                            output.WriteLine($"      {part}.{inner.Name}: {inner.Value.GetRawText().Length}");
                output.WriteLine($"    gate: {(body.TryGetProperty("gate", out var gateValue) ? gateValue.GetRawText().Length : 0)}");
                return (body, bytes);
            }

            async Task<JsonElement> Cli(params string[] arguments)
            {
                var run = await CliProcess.RunAsync(managedRoot, null, false, ["proposal", "trial", fixture.Proposal,
                    "--project", fixture.Project, "--report", fixture.Report, .. arguments, "--json"]);
                Assert.True(run.ExitCode == 0, run.Error);
                return JsonDocument.Parse(run.Output).RootElement.Clone();
            }

            var (summary, summaryBytes) = await Mcp("motif_trial");
            Assert.True(summaryBytes < SummaryBytes, summaryBytes + " bytes");
            var gate = summary.GetProperty("gate");
            Assert.True(gate.GetProperty("lostWords").GetInt64() >= TrialWords);
            Assert.True(gate.GetProperty("unexpectedLosses").GetArrayLength() <= 5);
            Assert.True(gate.GetProperty("omittedWords").GetInt64() > 0);
            Assert.True(summary.GetProperty("report").GetProperty("summary").GetProperty("flags").GetArrayLength() > 0);
            Assert.True(Same(summary, await Cli("--limit", "5")));

            var (difference, differenceBytes) = await Mcp("motif_trial", ("action", "read"), ("limit", 1));
            Assert.True(differenceBytes < SummaryBytes, differenceBytes + " bytes");
            Assert.True(Same(difference, await Cli("--limit", "1")));

            var (word, wordBytes) = await Mcp("motif_trial", ("action", "read"), ("detail", "full"), ("word", "extra7"));
            Assert.True(wordBytes < RowReadBytes, wordBytes + " bytes");
            Assert.Equal("extra7", word.GetProperty("report").GetProperty("word").GetProperty("row").GetProperty("word").GetString());
            Assert.True(Same(word, await Cli("--detail", "full", "--word", "extra7")));

            var (flagged, flaggedBytes) = await Mcp("motif_trial", ("action", "read"), ("detail", "full"), ("flag", "new-word-failures"), ("limit", 1));
            Assert.True(flaggedBytes < RowReadBytes, flaggedBytes + " bytes");
            Assert.Single(flagged.GetProperty("report").GetProperty("page").GetProperty("items").EnumerateArray());
            Assert.True(Same(flagged, await Cli("--detail", "full", "--flag", "new-word-failures", "--limit", "1")));

            var (failures, failuresBytes) = await Mcp("motif_trial", ("action", "read"), ("detail", "failures"), ("limit", 3));
            Assert.True(failuresBytes < 4 * RowReadBytes, failuresBytes + " bytes");
            Assert.NotEmpty(failures.GetProperty("report").GetProperty("pins").GetProperty("parsimonyPairs").EnumerateArray());

            // The rig's call shapes read whole lists.
            var whole = await Cli();
            var wholeGate = whole.GetProperty("gate");
            var lost = wholeGate.GetProperty("lostWords").GetInt64();
            Assert.False(wholeGate.TryGetProperty("omittedWords", out _));
            Assert.True(lost >= TrialWords);
            var wholeReport = whole.GetProperty("report");
            Assert.False(wholeReport.GetProperty("losses").TryGetProperty("omittedWords", out _));
            Assert.Equal(wholeGate.GetProperty("unexpectedLosses").GetArrayLength(),
                wholeReport.GetProperty("losses").GetProperty("newNoParseWords").GetArrayLength() +
                wholeReport.GetProperty("losses").GetProperty("newApprovedLossWords").GetArrayLength());
            Assert.NotEmpty(wholeReport.GetProperty("pins").GetProperty("parsimonyPairs").EnumerateArray());

            var retirement = await Cli("--limit", "200");
            Assert.True(retirement.GetProperty("report").GetProperty("losses").TryGetProperty("newlyLostReadings", out _));

            var wordforms = await Cli("--detail", "full", "--section", "wordforms", "--flag", "new-word-failures", "--limit", "200");
            var pageNode = wordforms.GetProperty("report").GetProperty("page");
            Assert.Equal("complete", pageNode.GetProperty("listAvailability").GetString());
            Assert.True(pageNode.GetProperty("totalMatching").GetInt64() >= TrialWords);
            Assert.True(pageNode.GetProperty("items").GetArrayLength() > 5);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
