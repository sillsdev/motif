using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Covers <c>config show</c> against the real <c>motif</c> apphost rather than the command layer, so the
/// documented defaults and the failure contract are proven for the surface an outside caller actually runs.
/// </summary>
public sealed class ConfigCommandArgvTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-config-argv-" + Guid.NewGuid().ToString("N"));

    public ConfigCommandArgvTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Project, string.Empty);
    }

    private string Project => Path.Combine(_root, "project.fwdata");

    [Fact]
    public void ShowReportsTheDocumentedDefaultsAsJsonWhenTheFileIsAbsent()
    {
        var result = Run($"config show --project \"{Project}\" --json");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
        using var document = JsonDocument.Parse(result.Output);
        Assert.True(document.RootElement.GetProperty("gateOnRegression").GetBoolean());
        Assert.False(document.RootElement.TryGetProperty("purgeOnApply", out _));
        Assert.False(document.RootElement.TryGetProperty("standaloneAssessmentCount", out _));
        var scopes = document.RootElement.GetProperty("scopes");
        Assert.Equal(1, scopes.GetArrayLength());
        var scope = scopes[0];
        Assert.Equal("default", scope.GetProperty("name").GetString());
        Assert.Equal("pangloss", scope.GetProperty("assessor").GetString());
        Assert.False(scope.TryGetProperty("engine", out _));
        var parserWorkLimit = scope.GetProperty("perWordParserWorkLimit");
        Assert.Equal(ParserWorkLimit.DefaultWork, parserWorkLimit.GetProperty("work").GetInt64());
        Assert.False(parserWorkLimit.GetProperty("isUnbounded").GetBoolean());
        Assert.Equal(1000, scope.GetProperty("perWordLimitMs").GetInt64());
    }

    [Fact]
    public void ShowReportsTheDocumentedDefaultsAsTextWhenTheFileIsAbsent()
    {
        var result = Run($"config show --project \"{Project}\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
        Assert.Contains("Regression gate: on", result.Output, StringComparison.Ordinal);
        Assert.Contains("default", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowRefusesAMalformedFileNamingTheLine()
    {
        File.WriteAllText(
            Path.Combine(_root, "project.motif.toml"),
            "[regression]\ngate = perhaps\n");

        var result = Run($"config show --project \"{Project}\" --json");

        Assert.Equal(2, result.ExitCode);
        var envelope = Envelope(result.Error);
        Assert.Equal(FailureReason.Refused, envelope.Reason);
        Assert.Contains("line 2", envelope.Message, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Output);
    }

    [Fact]
    public void ShowRefusesAnUnknownKeyRatherThanIgnoringIt()
    {
        File.WriteAllText(
            Path.Combine(_root, "project.motif.toml"),
            "[regression]\nsweep-drafts = true\n");

        var result = Run($"config show --project \"{Project}\" --json");

        Assert.Equal(2, result.ExitCode);
        var envelope = Envelope(result.Error);
        Assert.Equal(FailureReason.Refused, envelope.Reason);
        Assert.Contains("unknown key", envelope.Message, StringComparison.Ordinal);
        Assert.Contains("sweep-drafts", envelope.Message, StringComparison.Ordinal);
    }

    private static FailureEnvelope Envelope(string stderr) =>
        ProjectionJson.Deserialize<FailureEnvelope>(stderr)!;

    private CliRun Run(string arguments)
    {
        var executable = BuildOutput.Cli;
        var start = new ProcessStartInfo(executable)
        {
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment[MotifSettings.WorkerRoot] = _root;
        using var process = Process.Start(start)!;
        // Both pipes drain concurrently: a sequential read deadlocks past the pipe buffer.
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();
        Assert.True(process.WaitForExit((int)Wait.Scaled(TimeSpan.FromMinutes(30)).TotalMilliseconds),
            "The CLI process did not exit within 30 minutes (scaled by MOTIF_TEST_DEADLINE_SCALE).");
        return new CliRun(process.ExitCode, output, error);
    }

    private sealed record CliRun(int ExitCode, string Output, string Error);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
