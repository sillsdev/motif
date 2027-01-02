using System.Text;
using System.Text.Json;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed partial class PendingTrialArgvTests
{
    [Fact]
    public void ATrialAnswerSaysWhereItsTimeWent()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "trial-word", outcome = "capped", recoversAtWorkCap = 50_000_000L } },
        });

        var tried = CliInProcess.Run(root, parser, true, "trial", "--project", path, draftId, "--json");

        using var answer = JsonDocument.Parse(tried.Output);
        var phases = AssertTimes(answer.RootElement);
        foreach (var name in new[] { "cli-prequeue", "parse-before", "setup", "reuse-check", "parse-after", "report", "commit", "report-publish", "cli-report" })
            Assert.Contains(name, phases.Keys);
        foreach (var name in new[] { "second-pass-before", "second-pass-after" })
            Assert.True(phases[name].GetProperty("words").GetInt32() >= 1, name);
        var jobId = answer.RootElement.GetProperty("report").GetProperty("pins").GetProperty("trialJobId").GetString()!;

        var shown = CliInProcess.Run(root, parser, true, "jobs", "show", jobId, "--project", path, "--json");
        using var job = JsonDocument.Parse(shown.Output);
        Assert.Contains("report-publish", AssertTimes(job.RootElement).Keys);
        var shownText = CliInProcess.Run(root, parser, true, "jobs", "show", jobId, "--project", path);
        Assert.Contains("Took ", shownText.Output, StringComparison.Ordinal);

        var read = CliInProcess.Run(root, parser, true, "proposal", "trial", draftId, "--project", path,
            "--json");
        using var summary = JsonDocument.Parse(read.Output);
        AssertTimes(summary.RootElement);

        var text = CliInProcess.Run(root, parser, true, "trial", "--project", path, draftId, "--verbose");
        Assert.Contains("Took ", text.Output, StringComparison.Ordinal);
        var tableLines = text.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(tableLines, line => line == "Trial phases (seconds):");
        Assert.Contains(tableLines, line => line.TrimStart().StartsWith("cli-report", StringComparison.Ordinal));
        Assert.Contains(tableLines, line => line.TrimStart().StartsWith("total", StringComparison.Ordinal));
    }

    // The phases that are not parts of another one add up to the total, and stay small in the answer.
    private static Dictionary<string, JsonElement> AssertTimes(JsonElement answer)
    {
        Assert.True(answer.TryGetProperty("phases", out var listed), answer.GetRawText());
        var total = answer.GetProperty("totalSeconds").GetDouble();
        var phases = listed.EnumerateArray().ToDictionary(phase => phase.GetProperty("name").GetString()!,
            phase => phase.Clone());
        var sum = phases.Where(phase => phase.Key != "parser-overlap" &&
                !phase.Key.StartsWith("second-pass-", StringComparison.Ordinal))
            .Sum(phase => phase.Value.GetProperty("seconds").GetDouble());
        Assert.InRange(sum, total - 1, total + 1);
        Assert.True(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(listed)) < 1024, listed.GetRawText());
        return phases;
    }
}
