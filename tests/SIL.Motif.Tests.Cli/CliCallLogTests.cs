using SIL.Motif.Host;
using System.Text.Json.Nodes;
using SIL.Motif.Cli;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class CliCallLogTests : IDisposable
{
    private readonly string _directory = MachineScope.UniqueScratch("motif-cli-call-log-");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private IReadOnlyDictionary<string, string?> Environment(string? setting = null) => new Dictionary<string, string?>
    {
        ["MOTIF_CALL_LOG"] = setting ?? _directory,
        ["MOTIF_LANE"] = "lane-a",
    };

    [Fact]
    public void ACliInvocationIsLoggedWithItsExitCodeAndLane()
    {
        var exit = CliCallNote.Run(Environment(), ["query", "words"], () =>
        {
            CliCallNote.Current!.Name("query subject", new Dictionary<string, string> { ["project"] = "p" }, ["x"]);
            return 2;
        });

        Assert.Equal(2, exit);
        var line = JsonNode.Parse(File.ReadAllLines(Directory.GetFiles(_directory, "calls-*.jsonl").Single()).Single())!;
        Assert.Equal("cli", (string)line["surface"]!);
        Assert.Equal("query subject", (string)line["tool"]!);
        Assert.Equal("lane-a", (string)line["lane"]!);
        Assert.Equal(2, (int)line["exit"]!);
        Assert.Equal("user_error", (string)line["outcome"]!);
        Assert.Equal(["$0", "project"], line["argKeys"]!.AsArray().Select(key => (string)key!));
    }

    [Fact]
    public void PrivateWordArgumentIsRedactedInFullCallLog()
    {
        var exit = CliCallNote.Run(Environment("full:" + _directory), ["project", "publish"], () =>
        {
            CliCallNote.Current!.Name("project publish",
                new Dictionary<string, string> { ["project"] = "p", ["private-word"] = "zzsupersecretlogword" },
                ["publish"]);
            return 0;
        });

        Assert.Equal(0, exit);
        var text = File.ReadAllText(Directory.GetFiles(_directory, "calls-*.jsonl").Single());
        Assert.DoesNotContain("zzsupersecretlogword", text, StringComparison.OrdinalIgnoreCase);
        var line = JsonNode.Parse(text)!;
        Assert.Equal("<redacted>", (string)line["args"]!["private-word"]!);
    }

    [Fact]
    public void PrivateWordEqualsSyntaxIsRedactedInDefaultAndFullCallLog()
    {
        var defaultExit = CliCallNote.Run(Environment(), ["project", "publish", "--private-word=zzdefaultsecret"], () =>
        {
            CliCallNote.Current!.Name("project publish",
                new Dictionary<string, string> { ["project"] = "p", ["private-word=zzdefaultsecret"] = "true" },
                ["publish"]);
            return 2;
        });
        Assert.Equal(2, defaultExit);

        var fullExit = CliCallNote.Run(Environment("full:" + _directory), ["project", "publish", "--private-word=zzfullsecret"], () =>
        {
            CliCallNote.Current!.Name("project publish",
                new Dictionary<string, string> { ["project"] = "p", ["private-word=zzfullsecret"] = "true" },
                ["publish"]);
            return 2;
        });
        Assert.Equal(2, fullExit);

        var lines = File.ReadAllLines(Directory.GetFiles(_directory, "calls-*.jsonl").Single());
        Assert.Equal(2, lines.Length);
        foreach (var raw in lines)
        {
            Assert.DoesNotContain("zzdefaultsecret", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("zzfullsecret", raw, StringComparison.OrdinalIgnoreCase);
        }
        var defaultLine = JsonNode.Parse(lines[0])!;
        Assert.Contains("private-word", defaultLine["argKeys"]!.AsArray().Select(key => (string)key!));
        Assert.Equal("<redacted>".Length, (int)defaultLine["argSizes"]!["private-word"]!);
        var fullLine = JsonNode.Parse(lines[1])!;
        Assert.Equal("<redacted>", (string)fullLine["args"]!["private-word"]!);
    }

    [Fact]
    public void ACliLineCarriesAgentAndSessionFromTheEnvironmentAndNoProfile()
    {
        var environment = new Dictionary<string, string?>(Environment()) { ["MOTIF_AGENT"] = "claude", ["MOTIF_SESSION"] = "sess-9" };
        CliCallNote.Run(environment, ["x"], () => 0);

        var line = JsonNode.Parse(File.ReadAllLines(Directory.GetFiles(_directory, "calls-*.jsonl").Single()).Single())!;
        Assert.Equal("claude", (string)line["agent"]!);
        Assert.Equal("sess-9", (string)line["session"]!);
        Assert.Null(line["profile"]);
    }

    [Fact]
    public void WithNoSessionVariableCallsInOneProcessShareOneDerivedSession()
    {
        CliCallNote.Run(Environment(), ["x"], () => 0);
        CliCallNote.Run(Environment(), ["y"], () => 0);

        var sessions = File.ReadAllLines(Directory.GetFiles(_directory, "calls-*.jsonl").Single())
            .Select(text => (string)JsonNode.Parse(text)!["session"]!).Distinct().ToList();
        Assert.Single(sessions);
        Assert.Equal(sessions[0], SIL.Motif.Host.CallLog.ParentSession());
    }

    [Fact]
    public void AnExceptionIsLoggedAsAnInternalErrorAndStillPropagates()
    {
        Assert.Throws<InvalidOperationException>(() =>
            CliCallNote.Run(Environment(), ["x"], () => throw new InvalidOperationException()));

        var line = JsonNode.Parse(File.ReadAllLines(Directory.GetFiles(_directory, "calls-*.jsonl").Single()).Single())!;
        Assert.Equal("internal_error", (string)line["outcome"]!);
    }

    [Fact]
    public void OffLeavesTheInvocationUnlogged()
    {
        Assert.Equal(0, CliCallNote.Run(Environment("off"), ["x"], () => 0));
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void AnUnknownCommandIsLoggedAsUnknownWithoutItsTextOrValues()
    {
        const string privateText = "PRIVATE-CLI-IDENTIFIER-47F2";
        var environment = Environment();
        string[] args = [$"command-{privateText}", $"--field-{privateText}", privateText];
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = CliCallNote.Run(environment, args,
            () => global::SIL.Motif.Cli.Program.Run(args, output, error, environment, static (_, _) => { }));

        Assert.NotEqual(0, exit);
        var text = File.ReadAllText(Directory.GetFiles(_directory, "calls-*.jsonl").Single());
        Assert.DoesNotContain(privateText, text, StringComparison.Ordinal);
        Assert.Equal("unknown", (string)JsonNode.Parse(text.Split('\n')[0])!["tool"]!);
    }
}
