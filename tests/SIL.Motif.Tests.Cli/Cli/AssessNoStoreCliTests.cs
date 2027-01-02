using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class AssessNoStoreCliTests : IDisposable
{
    private readonly string _workerRoot = MachineScope.UniqueScratch("motif-assess-no-store-cli-");

    public AssessNoStoreCliTests()
    {
        Directory.CreateDirectory(_workerRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workerRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void NoStoreFlagIsForwardedToAssessRequest()
    {
        AssessRequest? captured = null;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MotifSettings.WorkerRoot] = _workerRoot,
        };

        global::SIL.Motif.Cli.Program.Run(
            ["assess", Path.Combine(_workerRoot, "absent.fwdata"), "--all-wordforms", "--no-store", "--json"],
            output, error, environment, static (_, _) => { }, request =>
            {
                captured = request;
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    "test.assess-intercepted", FailureReason.Refused, "Intercepted."));
            });

        Assert.NotNull(captured);
        Assert.True(captured!.NoStore);
    }

    [Fact]
    public void NoStoreRejectsExplicitValueAndOtherVerbsAndAssessmentFlag()
    {
        var project = Path.Combine(_workerRoot, "absent.fwdata");

        var explicitValue = Run($"assess \"{project}\" --all-wordforms --no-store=false");
        Assert.Equal(1, explicitValue.ExitCode);
        Assert.Contains("--no-store is a switch without a value", explicitValue.Error, StringComparison.Ordinal);

        var wrongVerb = Run($"baseline capture --project \"{project}\" --no-store");
        Assert.Equal(1, wrongVerb.ExitCode);
        Assert.Contains("--no-store is a switch without a value", wrongVerb.Error, StringComparison.Ordinal);

        var withStoredAssessment = Run($"assess \"{project}\" --assessment assessment/00000000-0000-0000-0000-000000000001 --no-store");
        Assert.Equal(1, withStoredAssessment.ExitCode);
        Assert.Contains("--assessment reads a stored Assessment", withStoredAssessment.Error, StringComparison.Ordinal);

        var withStoredAssessmentJson = Run($"assess \"{project}\" --assessment assessment/00000000-0000-0000-0000-000000000001 --no-store --json");
        Assert.Equal(1, withStoredAssessmentJson.ExitCode);
        var refusalJson = JsonNode.Parse(withStoredAssessmentJson.Error)!.AsObject();
        Assert.Equal(RefusalCodes.AssessNoStoreIncompatible, refusalJson["code"]!.GetValue<string>());
    }

    [Fact]
    public void RenderersShowProjectRevisionAndNoStoreNoticeInTextAndJson()
    {
        var bundleDigest = "sha256:" + new string('a', 64);
        var semanticDigest = "sha256:" + new string('b', 64);
        var token = new BaselineToken(
            "11111111-1111-1111-1111-111111111111",
            semanticDigest,
            "1",
            "2026-01-01T00:00:00Z",
            bundleDigest);
        var baseline = new BaselineCaptureResponse(token, "/projects/sample.fwdata",
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"), FieldWorksHeldProject: false, ReusedExistingBytes: false);
        var selection = new SelectionProjection(["motifa"], [new SelectionProvenanceEntry("pasted-words", 1)]);
        var response = new AssessCommandResponse(baseline, selection, [], "1 searches completed; 0 incomplete.\n")
        {
            NoStore = true,
            CompletionSummary = "1 searches completed; 0 incomplete.",
            Words = [new AssessmentWordResult("motifa", "analysed", false, "completed", 5)],
        };

        var text = AssessmentTextRenderer.RenderAssessed(response);
        Assert.Contains($"Project revision: {bundleDigest}", text, StringComparison.Ordinal);
        Assert.Contains($"Semantic digest: {semanticDigest}", text, StringComparison.Ordinal);
        Assert.Contains("(none — --no-store; nothing saved)", text, StringComparison.Ordinal);

        var fullJson = AssessSummary.Full(response);
        Assert.True(fullJson["noStore"]!.GetValue<bool>());
        Assert.Equal(bundleDigest, fullJson["projectRevision"]!.GetValue<string>());
        Assert.Equal(bundleDigest, fullJson["baseline"]!["token"]!["bundleDigest"]!.GetValue<string>());

        var page = AssessSummary.Page(response, 0, null, detailed: false);
        var summaryText = AssessmentTextRenderer.RenderAssessSummary(page, "/projects/sample.fwdata", asJson: false).Output;
        Assert.Contains($"Project revision: {bundleDigest}", summaryText, StringComparison.Ordinal);
        Assert.Contains($"Semantic digest: {semanticDigest}", summaryText, StringComparison.Ordinal);
        Assert.Contains("(none — --no-store; nothing saved)", summaryText, StringComparison.Ordinal);

        var summaryJson = AssessmentTextRenderer.RenderAssessSummary(page, "/projects/sample.fwdata", asJson: true).Output;
        var parsed = JsonNode.Parse(summaryJson)!.AsObject();
        Assert.True(parsed["noStore"]!.GetValue<bool>());
        Assert.Equal(bundleDigest, parsed["projectRevision"]!.GetValue<string>());
        Assert.Equal(bundleDigest, parsed["baselineToken"]!["bundleDigest"]!.GetValue<string>());
    }

    private CliProcessResult Run(string arguments)
    {
        var start = CliProcess.NewStart();
        start.Arguments = arguments;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        return CliInProcess.RunStart(start);
    }
}
