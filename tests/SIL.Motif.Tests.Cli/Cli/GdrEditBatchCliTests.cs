using System.Text.Json;
using SIL.Motif.Cli;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GdrEditBatchCliTests(PristineProjectFixture pristine) : IDisposable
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

    private string CreateProject(out string root)
    {
        root = MachineScope.UniqueScratch("motif-gdr-edit-batch-cli-");
        _roots.Add(root);
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    [Fact]
    public void RendersBatchSummaryWithRowStatuses()
    {
        var response = new GdrEditBatchResponse("draft-1", true,
        [
            new GdrEditBatchRow(1, "GDR-1", "GDR-1", "changed", ["discussion"]),
            new GdrEditBatchRow(2, "GDR-2", "GDR-2", "unchanged", []),
        ], 2, [], []);

        var rendered = CommandTextRenderer.Render(CommandOutcome<GdrEditBatchResponse>.Success(response), asJson: false);
        Assert.Contains("Staged 1 changed section(s) (1 unchanged) in draft-1 (2 operation(s)).", rendered.Output, StringComparison.Ordinal);
        Assert.Contains("line 1 GDR-1: changed (discussion)", rendered.Output, StringComparison.Ordinal);
        Assert.Contains("line 2 GDR-2: unchanged", rendered.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void GuideEditSyntaxAcceptsBatchFlag()
    {
        var syntax = CommandCatalog.Find("guide edit")!.Cli!.Syntax!;
        var parsed = CliOptionParser.Parse(syntax, ["edit", "--project", "p.fwdata", "--batch", "edits.jsonl"],
            commandWordCount: 1, enforceRequired: false, enforceGroups: false);
        Assert.True(parsed.Ok, parsed.Error);
        Assert.Equal("edits.jsonl", parsed.GetValue("batch"));
        Assert.Empty(parsed.Positionals);
    }

    [Fact]
    public void CombiningSectionIdAndBatchPrintsBothUsageLines()
    {
        var root = MachineScope.UniqueScratch("motif-gdr-edit-batch-usage-");
        _roots.Add(root);
        var run = CliInProcess.Run(root, null, true, "guide", "edit", "--project", "p.fwdata", "GDR-1", "--batch", "edits.jsonl");
        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("--from-file", run.Error, StringComparison.Ordinal);
        Assert.Contains("--batch", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void BatchFromStdinAndRelativeFilePathWorkEndToEnd()
    {
        var path = CreateProject(out var root);

        var stdinJsonl = JsonSerializer.Serialize(new { section = "GDR-1", text = "Edited over stdin." });
        var stdinStart = CliProcess.CreateStartInfo(root, null, true, "guide", "edit", "--project", path, "--batch", "-", "--json");
        var stdinRun = CliInProcess.RunStart(stdinStart, input: stdinJsonl);
        Assert.Equal(0, stdinRun.ExitCode);
        Assert.Contains("Edited over stdin.",
            new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: PendingChanges.DraftName)).Value!,
                Path.GetFileNameWithoutExtension(path)).Text, StringComparison.Ordinal);

        var subDir = Path.Combine(root, "batch-dir");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "gdr-2.md"), "Edited from relative file.");
        var batchPath = Path.Combine(subDir, "edits.jsonl");
        File.WriteAllText(batchPath, JsonSerializer.Serialize(new { section = "GDR-2", file = "gdr-2.md" }));

        var fileRun = CliInProcess.Run(root, null, true, "guide", "edit", "--project", path, "--batch", batchPath, "--json");
        Assert.Equal(0, fileRun.ExitCode);
        Assert.Contains("Edited from relative file.",
            new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: PendingChanges.DraftName)).Value!,
                Path.GetFileNameWithoutExtension(path)).Text, StringComparison.Ordinal);
    }
}
