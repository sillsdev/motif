using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Cli;
using SIL.Motif.Contract.Commands;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class McpInstallCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "motif-mcp-install-" + Guid.NewGuid().ToString("N"));
    private static readonly IReadOnlyDictionary<string, string?> NoEnvironment = new Dictionary<string, string?>();

    public McpInstallCommandTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private (int Exit, string Out, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = McpInstallCommand.Run(args, output, error, NoEnvironment, commandPath: "/opt/motif/motif");
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public void VsCodeAddsAServersEntryKeepingTheOtherServers()
    {
        var config = Path.Combine(_directory, "mcp.json");
        File.WriteAllText(config, """{"servers":{"other":{"command":"x"}},"inputs":[]}""");

        var result = Run("--client", "vscode", "--config", config);

        Assert.Equal(0, result.Exit);
        var report = JsonNode.Parse(result.Out)!;
        Assert.Equal("add", (string)report["action"]!);
        Assert.True((bool)report["written"]!);
        var written = JsonNode.Parse(File.ReadAllText(config))!;
        Assert.Equal("/opt/motif/motif", (string)written["servers"]!["motif"]!["command"]!);
        Assert.Equal("mcp", (string)written["servers"]!["motif"]!["args"]![0]!);
        Assert.Equal("stdio", (string)written["servers"]!["motif"]!["type"]!);
        Assert.NotNull(written["servers"]!["other"]);
        Assert.NotNull(written["inputs"]);
        Assert.True(result.Out.Length < 2000);
        Assert.False(string.IsNullOrWhiteSpace((string?)report["next"]));
    }

    [Fact]
    public void PreviewShowsTheChangeAndWritesNothing()
    {
        var config = Path.Combine(_directory, "claude_desktop_config.json");

        var result = Run("--client", "claude-desktop", "--config", config, "--preview");

        Assert.Equal(0, result.Exit);
        var report = JsonNode.Parse(result.Out)!;
        Assert.True((bool)report["preview"]!);
        Assert.False((bool)report["written"]!);
        Assert.Equal(config, (string)report["configFile"]!);
        Assert.Equal("mcpServers", (string)report["serversKey"]!);
        Assert.Equal("mcp", (string)report["after"]!["args"]![0]!);
        Assert.False(File.Exists(config));
    }

    [Fact]
    public void ARepeatChangesNothingAndAChangedCommandUpdates()
    {
        var config = Path.Combine(_directory, "mcp.json");
        Assert.Equal(0, Run("--client", "vscode", "--config", config).Exit);

        var again = JsonNode.Parse(Run("--client", "vscode", "--config", config).Out)!;
        Assert.Equal("unchanged", (string)again["action"]!);

        File.WriteAllText(config, """{"servers":{"motif":{"type":"stdio","command":"/old/motif","args":["mcp"]}}}""");
        var updated = JsonNode.Parse(Run("--client", "vscode", "--config", config).Out)!;
        Assert.Equal("update", (string)updated["action"]!);
        Assert.Equal("/old/motif", (string)updated["before"]!["command"]!);
    }

    [Fact]
    public void AFileThatIsNotPlainJsonIsRefusedAndLeftAlone()
    {
        var config = Path.Combine(_directory, "mcp.json");
        const string original = "{\n  // my servers\n  \"servers\": {}\n}";
        File.WriteAllText(config, original);

        var result = Run("--client", "vscode", "--config", config);

        Assert.Equal(2, result.Exit);
        Assert.Equal("", result.Out);
        var failure = JsonNode.Parse(result.Error)!;
        Assert.Equal(HostRefusalCodes.CliMcpConfigUnreadable, (string)failure["code"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)failure["next"]));
        Assert.Equal(original, File.ReadAllText(config));
    }

    [Fact]
    public void PreviewOfAFileThatIsNotPlainJsonStillShowsTheEntryToPasteAndWritesNothing()
    {
        var config = Path.Combine(_directory, "mcp.json");
        const string original = "{\n  // my servers\n  \"servers\": {}\n}";
        File.WriteAllText(config, original);

        var result = Run("--client", "vscode", "--config", config, "--preview");

        Assert.Equal(0, result.Exit);
        var report = JsonNode.Parse(result.Out)!;
        Assert.Equal("manual", (string)report["action"]!);
        Assert.False((bool)report["written"]!);
        Assert.Equal("/opt/motif/motif", (string)report["after"]!["command"]!);
        Assert.Equal(original, File.ReadAllText(config));
    }

    [Theory]
    [InlineData]
    [InlineData("--client", "emacs")]
    [InlineData("--client", "vscode", "--bogus")]
    public void AMissingOrUnknownClientIsRefusedWithItsCode(params string[] args)
    {
        var result = Run(args);

        Assert.Equal(1, result.Exit);
        var failure = JsonNode.Parse(result.Error)!;
        Assert.Equal(HostRefusalCodes.CliMcpClientUnknown, (string)failure["code"]!);
        Assert.Contains("vscode", (string)failure["next"]! + (string)failure["message"]!);
    }

    [Fact]
    public void ClaudeDesktopUsesTheMcpServersKeyAndNoType()
    {
        var config = Path.Combine(_directory, "claude_desktop_config.json");
        File.WriteAllText(config, "{}");
        var result = Run("--client", "claude-desktop", "--config", config, "--preview");
        Assert.Equal(0, result.Exit);
        Assert.Null(JsonNode.Parse(result.Out)!["after"]!["type"]);
    }
}
