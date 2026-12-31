using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GuideSourceLinkBatchCliTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly List<string> _roots = [];

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void LinksFromStandardInputAndReportsOneResultPerLine()
    {
        var root = MachineScope.UniqueScratch("motif-guide-link-batch-cli-");
        _roots.Add(root);
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        Assert.True(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "grammar", "A Grammar of Koro", Citation: "Smith 1998"),
            TestActors.Person).Succeeded);
        var line = JsonSerializer.Serialize(new { section = "GDR-1", source = "A Grammar of Koro", at = "p. 2" });
        var start = CliProcess.CreateStartInfo(root, null, true, "guide", "source", "link", "--project", path, "--batch", "-", "--json");

        var run = CliInProcess.RunStart(start, input: line + "\n" + line + "\n");

        Assert.Equal(0, run.ExitCode);
        using var document = JsonDocument.Parse(run.Output);
        Assert.Equal(["changed", "unchanged"], Rows(document.RootElement));
    }

    [Theory]
    [InlineData("GDR-1", "--batch", "links.jsonl")]
    [InlineData("--at", "p. 2", "--batch", "links.jsonl")]
    public void ASectionOrPlaceBesideABatchPrintsBothUsageLines(params string[] extra)
    {
        var root = MachineScope.UniqueScratch("motif-guide-link-batch-usage-");
        _roots.Add(root);

        var run = CliInProcess.Run(root, null, true, ["guide", "source", "link", "--project", "p.fwdata", .. extra]);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("<source-id-or-title>", run.Error, StringComparison.Ordinal);
        Assert.Contains("--batch", run.Error, StringComparison.Ordinal);
    }

    private static string[] Rows(JsonElement element)
    {
        if (element.TryGetProperty("rows", out var rows))
            return rows.EnumerateArray().Select(row => row.GetProperty("result").GetString()!).ToArray();
        return element.EnumerateObject().Where(property => property.Value.ValueKind == JsonValueKind.Object)
            .SelectMany(property => Rows(property.Value)).ToArray();
    }
}
