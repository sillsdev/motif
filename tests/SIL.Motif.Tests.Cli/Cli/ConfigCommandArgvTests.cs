using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Covers <c>config show</c> against the real <c>motif</c> apphost rather than the command layer, so the
/// documented defaults and the failure contract are proven for the surface an outside caller actually runs.
/// </summary>
public sealed class ConfigCommandArgvTests : IDisposable
{
    private readonly string _root =
        MachineScope.UniqueScratch("motif-config-argv-");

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

    [Fact]
    public void ShowWarnsAboutRegisteredReviewWordSetsOmittedFromGateWordSets()
    {
        File.WriteAllText(
            Path.Combine(_root, "project.motif.toml"),
            "[gate]\nword-sets = [\"gold\"]\n" +
            "[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nselection = \"Gold\"\n" +
            "[[review-word-set]]\nid = \"z-extra\"\nname = \"Z Extra\"\nrole = \"regression\"\nselection = \"ZExtra\"\n" +
            "[[review-word-set]]\nid = \"a-extra\"\nname = \"A Extra\"\nrole = \"negative\"\nmanifest = \"a-extra.jsonl\"\n");

        var jsonResult = Run($"config show --project \"{Project}\" --json");
        Assert.Equal(0, jsonResult.ExitCode);
        using var document = JsonDocument.Parse(jsonResult.Output);
        var unlisted = document.RootElement.GetProperty("unlistedWordSets")
            .EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Equal(["a-extra", "z-extra"], unlisted);

        var textResult = Run($"config show --project \"{Project}\"");
        Assert.Equal(0, textResult.ExitCode);
        Assert.Contains("Warning: review word set(s) omitted from [gate] word-sets (skipped by Trials): a-extra, z-extra",
            textResult.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AddWordSetRegistersAndActivatesFromCliAndShowReportsClean()
    {
        var wordsFile = Path.Combine(_root, "never.txt");
        File.WriteAllText(wordsFile, "badone\nbadtwo\n");

        var addResult = Run(
            $"config add-word-set --project \"{Project}\" --id bad-forms --name \"Bad forms\" --role negative " +
            $"--words \"{wordsFile}\" --reason \"confirmed wrong\" --confirmed-by \"Ada\" --ws qaa --json");
        Assert.Equal(0, addResult.ExitCode);
        using (var doc = JsonDocument.Parse(addResult.Output))
        {
            Assert.Equal("bad-forms", doc.RootElement.GetProperty("id").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("wordCount").GetInt32());
            Assert.True(doc.RootElement.GetProperty("activated").GetBoolean());
        }

        // Drop an unregistered broken file into SharedSettings and verify config show warns in text + JSON.
        var shared = Path.Combine(_root, "SharedSettings");
        File.WriteAllText(Path.Combine(shared, "orphan.jsonl"), "not json\n");

        var showJson = Run($"config show --project \"{Project}\" --json");
        Assert.Equal(0, showJson.ExitCode);
        using (var doc = JsonDocument.Parse(showJson.Output))
        {
            Assert.Equal(["bad-forms"], doc.RootElement.GetProperty("gateWordSets").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.Equal(["SharedSettings/orphan.jsonl"], doc.RootElement.GetProperty("unregisteredWordSets").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.Single(doc.RootElement.GetProperty("unreadableWordSets").EnumerateArray());
        }

        var showText = Run($"config show --project \"{Project}\"");
        Assert.Equal(0, showText.ExitCode);
        Assert.Contains("Warning: unregistered review word set file(s) in SharedSettings", showText.Output, StringComparison.Ordinal);
        Assert.Contains("Warning: unreadable review word set(s):", showText.Output, StringComparison.Ordinal);
    }

    private static FailureEnvelope Envelope(string stderr) =>
        ProjectionJson.Deserialize<FailureEnvelope>(stderr)!;

    private CliProcessResult Run(string arguments)
    {
        var start = CliProcess.NewStart();
        start.Arguments = arguments;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.Environment[MotifSettings.WorkerRoot] = _root;
        return CliInProcess.RunStart(start);
    }


    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
