using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class ReportProblemPrivacyTests : IDisposable
{
    private const string Canary = "UNPUBLISHED-VERSE-CANARY-77";
    private readonly string _root = MachineScope.UniqueScratch("motif-report-problem-");

    public ReportProblemPrivacyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void BuildPreviewStripsCanaryUsernamesAndLocalPathsAndNeverSends()
    {
        var projectDir = Path.Combine(_root, "SecretLang");
        Directory.CreateDirectory(projectDir);
        var fwData = Path.Combine(projectDir, "SecretLang.fwdata");
        File.WriteAllText(fwData, "<languageproject />");

        var logPath = ProjectDiagnosticLog.PathFor(fwData);
        File.WriteAllLines(logPath,
        [
            $"2026-12-29T12:00:00Z apply.reconciliation-needed System.IO.IOException: verse {Canary} speaker=\"Elena_Speaker\" C:\\Users\\alice_tester\\Projects\\SecretLang\\SecretLang.fwdata",
            $"2026-12-29T12:01:00Z gloss=sacred_water vernacular=kapaloma {Canary} /home/alice_tester/SecretLang/SecretLang.fwdata",
        ]);

        var outcome = ReportProblemCommand.BuildPreview(new ReportProblemRequest(fwData, Preview: true));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);

        var bundle = outcome.Value!;
        Assert.True(bundle.Preview);
        Assert.False(bundle.Sent);
        Assert.Equal("<project>", bundle.ProjectLabel);
        Assert.NotEmpty(bundle.RedactedLogLines);

        var serialized = JsonSerializer.Serialize(bundle);
        Assert.DoesNotContain(Canary, serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretLang", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice_tester", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Elena_Speaker", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kapaloma", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root, serialized, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Environment.UserName) && Environment.UserName.Length >= 2)
            Assert.DoesNotContain(Environment.UserName, serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildPreviewWithoutProjectReturnsRedactedMachineBundle()
    {
        var outcome = ReportProblemCommand.BuildPreview(new ReportProblemRequest(null, Preview: true));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(outcome.Value!.Preview);
        Assert.False(outcome.Value.Sent);
        Assert.Equal("<none>", outcome.Value.ProjectLabel);
        Assert.Contains("Nothing was sent", outcome.Value.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RedactJsonStripsSensitiveFieldsAndCanaryTokens()
    {
        var raw = JsonSerializer.Serialize(new
        {
            tool_name = "motif_query",
            tool_input = new
            {
                project = @"C:\Users\robert_smith\FieldWorks\Lang\Lang.fwdata",
                gloss = "sacred river",
                verse = Canary,
                speaker = "Mateo_Speaker",
                vernacular = "talamanca",
                note = $"Check {Canary} in /home/robert_smith/notes.txt",
            },
        });

        var redacted = ProblemRedactor.RedactJson(raw, @"C:\Users\robert_smith\FieldWorks\Lang\Lang.fwdata", ["robert_smith"]);
        Assert.DoesNotContain(Canary, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sacred river", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Mateo_Speaker", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("talamanca", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("robert_smith", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\Users", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home/", redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RedactJsonAllowlistStripsUnlistedKeysAndSpacedCrossPlatformPaths()
    {
        var raw = JsonSerializer.Serialize(new
        {
            tool_name = "motif_query",
            tool_response = new
            {
                citationForm = Canary,
                surface_form = "kapaloma",
                speaker_name = "elena_speaker",
                command = "cat /home/alice_tester/My Project/SecretLang.fwdata",
                error = "Failed reading C:/Users/alice_tester/My Project/SecretLang.fwdata",
                custom_field = "lowercase unpublished gloss",
            },
        });

        var redacted = ProblemRedactor.RedactJson(raw, null, ["alice_tester"]);
        Assert.DoesNotContain(Canary, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kapaloma", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("elena_speaker", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice_tester", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("My Project", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretLang", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unpublished", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("motif_query", redacted, StringComparison.Ordinal);

        var textRedacted = ProblemRedactor.RedactText(
            "Read C:/Users/alice_tester/My Project/SecretLang.fwdata and /home/alice_tester/My Project/SecretLang.fwdata",
            null,
            ["alice_tester"]);
        Assert.DoesNotContain("alice_tester", textRedacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("My Project", textRedacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretLang", textRedacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:/", textRedacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home/", textRedacted, StringComparison.OrdinalIgnoreCase);
    }
}
