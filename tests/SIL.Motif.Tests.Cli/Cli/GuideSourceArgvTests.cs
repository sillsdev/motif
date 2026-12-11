using System.Diagnostics;
using SIL.Motif.Cli;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary><c>guide source</c> through the CLI: the argument shapes and the refusals that need no Baseline.</summary>
public sealed class GuideSourceArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-source-argv-" + Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot = Path.Combine(Path.GetTempPath(), "motif-source-worker-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public GuideSourceArgvTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_workerRoot);
        _project = Path.Combine(_root, "p.fwdata");
        File.WriteAllText(_project, "<languageproject>\n<rt class=\"LangProject\" guid=\"" +
            Guid.Parse("1c2d3e4f-5a6b-4c7d-8e9f-0a1b2c3d4e5f") + "\">\n</rt>\n</languageproject>\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_workerRoot, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void AMalformedCallPrintsTheUsageLineOfTheCommandItNames()
    {
        var unknown = Run("guide", "source", "promote", "--project", _project);
        Assert.NotEqual(0, unknown.ExitCode);
        Assert.Contains("guide source (add | link | list)", unknown.Output + unknown.Error, StringComparison.Ordinal);

        var noTitle = Run("guide", "source", "add", "--kind", "grammar", "--project", _project);
        Assert.NotEqual(0, noTitle.ExitCode);
        Assert.Contains("guide source add --project", noTitle.Output + noTitle.Error, StringComparison.Ordinal);

        var noSource = Run("guide", "source", "link", "GDR-1", "--project", _project);
        Assert.NotEqual(0, noSource.ExitCode);
        Assert.Contains("guide source link --project", noSource.Output + noSource.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ListOnAProjectWithNoBaselineSaysSoAndAddRefusesWithAUnknownKindCode()
    {
        var listed = Run("guide", "source", "list", "--project", _project, "--json");
        Assert.True(listed.ExitCode == 0, listed.Error);
        Assert.Contains("\"hasBaseline\":false", listed.Output.Replace(" ", ""), StringComparison.Ordinal);

        var added = Run("guide", "source", "add", "--kind", "oracle", "--title", "X", "--citation", "c", "--project", _project, "--json");
        Assert.NotEqual(0, added.ExitCode);
        Assert.Contains("guide-source.kind-unknown", added.Output + added.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedPatternCallPrintsTheUsageLineOfTheCommandItNames()
    {
        var unknown = Run("guide", "pattern", "remove-form", "--project", _project);
        Assert.NotEqual(0, unknown.ExitCode);
        Assert.Contains("guide pattern (add | retire | approve)", unknown.Output + unknown.Error, StringComparison.Ordinal);

        var tooFewForms = Run("guide", "pattern", "add", "GDR-1", "one", "--project", _project);
        Assert.NotEqual(0, tooFewForms.ExitCode);
        Assert.Contains("guide pattern add --project", tooFewForms.Output + tooFewForms.Error, StringComparison.Ordinal);

        var noId = Run("guide", "pattern", "retire", "--project", _project);
        Assert.NotEqual(0, noId.ExitCode);
        Assert.Contains("guide pattern retire --project", noId.Output + noId.Error, StringComparison.Ordinal);

        var strayFlag = Run("guide", "pattern", "retire", "x", "--bogus", "1", "--project", _project);
        Assert.NotEqual(0, strayFlag.ExitCode);
        Assert.Contains("guide pattern retire --project", strayFlag.Output + strayFlag.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("apply.dangling-links")]
    [InlineData("apply.stale-links")]
    public void TheNextStepOfAnApplyLinkRefusalIsACommandTheCliAccepts(string code)
    {
        var facts = new Dictionary<string, string> { ["pattern"] = "i_pattern1", ["proposalId"] = "P-1", ["section"] = "i_sect1" };
        var text = CliNext.For(SIL.Motif.Contract.Responses.FailureReason.Refused, code, "Refused.", facts);
        var start = text.IndexOf("Run `motif ", StringComparison.Ordinal);
        Assert.True(start >= 0, text);
        var command = text[(start + "Run `motif ".Length)..];
        command = command[..command.IndexOf('`', StringComparison.Ordinal)];
        var arguments = System.Text.RegularExpressions.Regex.Matches(command, "\"[^\"]*\"|<[^>]*>|\\S+")
            .Select(match => match.Value.Trim('"')).Select(value => value == "<fwdata>" ? _project : value)
            .Select(value => value.StartsWith('<') ? "x" : value).ToArray();

        var ran = Run(arguments);

        Assert.DoesNotContain("Usage:", ran.Output + ran.Error, StringComparison.Ordinal);
    }

    private (int ExitCode, string Output, string Error) Run(params string[] arguments)
    {
        var start = new ProcessStartInfo(BuildOutput.Cli)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment[RunnerOptions.RootVariable] = _workerRoot;
        start.Environment[CommandSurfacePolicy.DeveloperCommandsEnvironmentVariable] = null;
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = null;
        using var process = Process.Start(start)!;
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();
        Assert.True(process.WaitForExit((int)Wait.Scaled(TimeSpan.FromMinutes(30)).TotalMilliseconds),
            "The CLI process did not exit within 30 minutes (scaled by MOTIF_TEST_DEADLINE_SCALE).");
        return (process.ExitCode, output, error);
    }
}
