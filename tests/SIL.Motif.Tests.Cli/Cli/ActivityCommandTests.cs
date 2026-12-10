using System.Text.Json;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class ActivityCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-activity-cli-" + Guid.NewGuid().ToString("N"));

    public ActivityCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string WriteLog()
    {
        var path = Path.Combine(_root, "activity.jsonl");
        File.WriteAllLines(path,
        [
            "{\"tool\":\"motif_overview\",\"outcome\":\"user_error\",\"code\":\"baseline.missing\"}",
            "{\"tool\":\"motif_capture_baseline\",\"outcome\":\"ok\",\"followedPrev\":true}",
            "{\"tool\":\"motif_overview\",\"outcome\":\"ok\",\"followedPrev\":false}",
        ]);
        return path;
    }

    private (int ExitCode, string Output, string Error) Run(string arguments)
    {
        var result = CliInProcess.RunCommandLine(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, false, arguments);
        return (result.ExitCode, result.Output, result.Error);
    }

    [Fact]
    public void ActivityIsAReleasedReadCommandAndAnAgentTool()
    {
        var command = Assert.Single(CommandCatalog.All, candidate => candidate.Name == "activity");

        Assert.Equal(CommandSurface.Released, command.Surface);
        Assert.True(command.IsAgentTool);
    }

    [Fact]
    public void JsonReportsCallsByToolErrorsRefusalsByCodeAndFollowedAndIgnoredNext()
    {
        var result = Run($"activity --log \"{WriteLog()}\" --json");

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal(3, root.GetProperty("total").GetInt32());
        Assert.Equal(1, root.GetProperty("errors").GetInt32());
        Assert.Equal(2, root.GetProperty("byTool").GetProperty("motif_overview").GetInt32());
        Assert.Equal(1, root.GetProperty("refusalsByCode").GetProperty("baseline.missing").GetInt32());
        Assert.Equal(1, root.GetProperty("followedNext").GetInt32());
        Assert.Equal(1, root.GetProperty("ignoredNext").GetInt32());
    }

    [Fact]
    public void JsonAndTextReportSpanRepeatsAndNeverCalledVerbsAndDefaultTools()
    {
        var path = Path.Combine(_root, "repeats.jsonl");
        File.WriteAllLines(path,
        [
            "{\"ts\":\"2026-12-01T02:10:00Z\",\"lane\":\"swh\",\"surface\":\"cli\",\"tool\":\"proposal trial export\",\"argHash\":\"a\",\"argKeys\":[\"cursor\"],\"outcome\":\"ok\"}",
            "{\"ts\":\"2026-12-01T02:20:00Z\",\"lane\":\"swh\",\"surface\":\"cli\",\"tool\":\"proposal trial export\",\"argHash\":\"a\",\"argKeys\":[\"cursor\"],\"outcome\":\"ok\"}",
            "{\"ts\":\"2026-12-03T04:00:00Z\",\"surface\":\"mcp\",\"tool\":\"motif_overview\",\"outcome\":\"ok\"}",
        ]);

        using var json = JsonDocument.Parse(Run($"activity --log \"{path}\" --json").Output);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("repeatedCalls").GetInt32());
        Assert.Equal(1, root.GetProperty("repeatsByLaneHour").GetProperty("swh 2026-12-01T02").GetInt32());
        Assert.Equal(2, root.GetProperty("bySurface").GetProperty("cli").GetInt32());
        var verbs = new List<string?>();
        var tools = new List<string?>();
        var page = root.Clone();
        while (true)
        {
            verbs.AddRange(page.GetProperty("neverCalledVerbs").EnumerateArray().Select(item => item.GetString()));
            tools.AddRange(page.GetProperty("neverCalledDefaultTools").EnumerateArray().Select(item => item.GetString()));
            if (!page.TryGetProperty("nextCursor", out var next)) break;
            using var more = JsonDocument.Parse(Run($"activity --log \"{path}\" --json --cursor {next.GetString()}").Output);
            page = more.RootElement.Clone();
        }
        Assert.Contains("warnings", verbs);
        Assert.DoesNotContain("overview", verbs);
        Assert.NotEmpty(tools);
        var text = Run($"activity --log \"{path}\"").Output;
        Assert.Contains("Span: 2026-12-01 02:10Z to 2026-12-03 04:00Z", text);
        Assert.Contains("swh proposal trial export: 1 repeats of 2 calls", text);
        Assert.Contains("Never called:", text);
    }

    [Fact]
    public void TextNamesEachMeasure()
    {
        var result = Run($"activity --log \"{WriteLog()}\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("baseline.missing", result.Output);
        Assert.Contains("motif_overview", result.Output);
        Assert.Contains("followed", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ALogThatIsNotThereIsARefusalNotACrash()
    {
        var result = Run($"activity --log \"{Path.Combine(_root, "absent.jsonl")}\" --json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("activity.log-unreadable", result.Error);
    }
}
