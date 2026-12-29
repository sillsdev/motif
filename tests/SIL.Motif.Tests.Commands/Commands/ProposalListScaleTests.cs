using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Model.Effects;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>Lists a project with many large Proposals, each list in a CLI process of its own.</summary>
public sealed class ProposalListScaleTests(ITestOutputHelper output) : IDisposable
{
    private const int Proposals = 64;
    private const int Operations = 25_000;
    private const int Words = 5_000;
    private readonly string _root = MachineScope.Scratch("SIL.Motif.ProposalListScale", Guid.NewGuid().ToString("N"));

    // Running out of memory fails the test; a figure over its limit is only said.
    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public async Task ListingAProjectWithManyLargeProposalsFinishes()
    {
        Directory.CreateDirectory(_root);
        string project;
        var build = Stopwatch.StartNew();
        using (var fixture = new TrialsTests.ProjectFixture(_root))
        {
            Seed(fixture);
            project = fixture.Project.FullFwDataPath;
        }
        var bytes = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
        Say($"PROPOSAL_LIST store proposals={Proposals} megabytes={bytes / 1_000_000} buildSeconds={build.Elapsed.TotalSeconds:0}");

        await List("page", project, expectedRows: null, limitMegabytes: 1_000, limitSeconds: 30);
        await List("empty-status", project, expectedRows: 0, limitMegabytes: 500, limitSeconds: 10, "--status", "draft");
        await List("everything", project, expectedRows: Proposals, limitMegabytes: 1_500, limitSeconds: 60,
            "--include-set-aside", "--limit", "200");
    }

    private static void Seed(TrialsTests.ProjectFixture fixture)
    {
        var words = Enumerable.Range(0, Words).Select(index => new AssessedWord("w" + index, "analysed", [])).ToArray();
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.Coverage, words);
        var effects = Enumerable.Range(0, Operations).Select(index => new ExpectedEffect(CanonicalId.Mint(),
            "lexical/lexSense/gloss", new Dictionary<string, string> { ["en"] = "before " + index },
            new Dictionary<string, string> { ["en"] = "after " + index })).ToArray();
        for (var index = 0; index < Proposals; index++)
        {
            var proposal = fixture.SaveLargeProposal(Operations);
            fixture.RecordAssessment(proposal, "trial-root-" + index, AssessmentKinds.Coverage, words: words);
            fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial-" + index, ["trial-root-" + index],
                allWords: true, effects: effects, baselineAssessmentIds: ["project-root"]);
        }
    }

    private async Task List(string read, string project, int? expectedRows, long limitMegabytes, int limitSeconds,
        params string[] options)
    {
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "worker-" + read), null, false,
            ["proposals", "--project", project, "--json", .. options]);
        var watch = Stopwatch.StartNew();
        using var child = TestChildren.Start(start);
        var peakKiloBytes = 0L;
        using var sample = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (!child.Exited.IsCompleted && watch.Elapsed < TestChildren.CliDeadline)
        {
            peakKiloBytes = Math.Max(peakKiloBytes, PeakKiloBytes(child.Id));
            await sample.WaitForNextTickAsync();
        }
        var seconds = watch.Elapsed.TotalSeconds;
        Assert.True(child.Exited.IsCompleted, $"{read} did not finish within {TestChildren.CliDeadline}.");
        var text = await child.Output;

        Assert.True(child.ExitCode == 0, $"{read} exited {child.ExitCode}: {await child.Error}{text}");
        using var document = JsonDocument.Parse(text);
        var rows = Rows(document.RootElement);
        if (expectedRows is { } expected) Assert.Equal(expected, rows);
        else Assert.InRange(rows, 1, Proposals);
        var megabytes = peakKiloBytes / 1024;
        Say($"PROPOSAL_LIST read={read} rows={rows} peakMegabytes={megabytes} seconds={seconds:0.0}");
        if (megabytes > limitMegabytes)
            Say($"WARNING {read} peaked at {megabytes} MB, over {limitMegabytes} MB.");
        if (seconds > limitSeconds) Say($"WARNING {read} took {seconds:0.0} s, over {limitSeconds} s.");
    }

    private static int Rows(JsonElement root)
    {
        if (root.TryGetProperty("proposals", out var rows)) return rows.GetArrayLength();
        foreach (var property in root.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("proposals", out var inner))
                return inner.GetArrayLength();
        throw new InvalidOperationException("The answer has no proposals: " + root.GetRawText());
    }

    // Zero once the process has gone; Linux keeps the high-water mark while it lives.
    private static long PeakKiloBytes(int process)
    {
        try
        {
            return File.ReadLines($"/proc/{process}/status").Where(line => line.StartsWith("VmHWM:", StringComparison.Ordinal))
                .Select(line => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])).FirstOrDefault();
        }
        catch (IOException)
        {
            return 0;
        }
    }

    // The nightly run's summary page shows the figures without opening the results.
    private void Say(string line)
    {
        output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            File.AppendAllText(summary, line + Environment.NewLine);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
