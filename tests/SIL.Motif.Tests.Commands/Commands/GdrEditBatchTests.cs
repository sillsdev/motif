using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Atomic multi-section Grammar Guide edits in a single project load.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GdrEditBatchTests(
    PristineProjectFixture pristine,
    GdrEditBatchTests.SharedGdrEditBatchFixture shared)
    : IClassFixture<GdrEditBatchTests.SharedGdrEditBatchFixture>, IDisposable
{
    public sealed class SharedGdrEditBatchFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-gdr-edit-batch-shared-");
        private SavedStates? _states;
        private string? _fwDataPath;

        internal string RestoreSeededProject(PristineProjectFixture pristine, out string root)
        {
            if (_states is null)
            {
                Directory.CreateDirectory(_root);
                using (var cache = pristine.NewScratch())
                {
                    SeededGdrs.Seed(cache);
                    SeededGdrs.SeedRecord(cache, "GDR-3", "Section 3");
                    new FwDataProjectLoader().Save(cache);
                    _fwDataPath = cache.ProjectId.Path;
                }
                var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), _root);
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                _states = new SavedStates(Path.GetDirectoryName(_fwDataPath)!, _root);
            }
            root = _root;
            return _states.Restore("base", () => _fwDataPath!);
        }

        public void Dispose()
        {
            _states?.Dispose();
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    private readonly List<string> _roots = [];

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private string CreateSeededProject(out string root) =>
        shared.RestoreSeededProject(pristine, out root);

    private static string CurrentBody(string path, string id)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return new GdrMarkdownView(shown.Value!, Path.GetFileNameWithoutExtension(path)).Text;
    }

    [Fact]
    public void EditsMultipleSectionsInOneProjectLoadAndReportsUnchangedRows()
    {
        var path = CreateSeededProject(out var root);
        var body2 = CurrentBody(path, "GDR-2");
        var file3 = Path.Combine(root, "gdr-3.md");
        File.WriteAllText(file3, "Updated body for section three.");
        var jsonl = string.Join("\n",
        [
            JsonSerializer.Serialize(new { section = "GDR-1", text = "Updated body for section one." }),
            JsonSerializer.Serialize(new { section = "GDR-2", text = body2 }),
            JsonSerializer.Serialize(new { section = "GDR-3", file = file3 }),
        ]);

        var parsed = GdrEditCommands.ParseEditBatch(jsonl);
        Assert.True(parsed.Succeeded, parsed.Refusal?.Message);
        Assert.Equal(3, parsed.Value!.Count);

        var loads = 0;
        var result = GdrEditCommands.EditBatch(new GdrEditBatchRequest(path, parsed.Value), TestActors.Person, () => loads++);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(1, loads);
        Assert.True(result.Value!.Staged);
        Assert.True(result.Value.OperationCount > 0);
        Assert.Collection(result.Value.Rows,
            first => { Assert.Equal("GDR-1", first.Abbreviation); Assert.Equal("changed", first.Status); Assert.NotEmpty(first.Fields); },
            second => { Assert.Equal("GDR-2", second.Abbreviation); Assert.Equal("unchanged", second.Status); Assert.Empty(second.Fields); },
            third => { Assert.Equal("GDR-3", third.Abbreviation); Assert.Equal("changed", third.Status); Assert.NotEmpty(third.Fields); });

        var asOf1 = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: PendingChanges.DraftName));
        Assert.Contains("Updated body for section one.",
            new GdrMarkdownView(asOf1.Value!, Path.GetFileNameWithoutExtension(path)).Text, StringComparison.Ordinal);
        var asOf3 = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-3", AsOf: PendingChanges.DraftName));
        Assert.Contains("Updated body for section three.",
            new GdrMarkdownView(asOf3.Value!, Path.GetFileNameWithoutExtension(path)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesWholeBatchAtomicallyWhenOneSectionIsInvalidOrMissing()
    {
        var path = CreateSeededProject(out _);
        var body2 = CurrentBody(path, "GDR-2");
        var jsonl = string.Join("\n",
        [
            JsonSerializer.Serialize(new { section = "GDR-1", text = "Valid edit that must not stage." }),
            JsonSerializer.Serialize(new { section = "GDR-2", text = body2 }),
            JsonSerializer.Serialize(new { section = "GDR-999", text = "Missing section." }),
            JsonSerializer.Serialize(new { section = "GDR-3", text = "```python\nprint('not allowed')\n```" }),
        ]);

        var parsed = GdrEditCommands.ParseEditBatch(jsonl);
        Assert.True(parsed.Succeeded, parsed.Refusal?.Message);

        var loads = 0;
        var result = GdrEditCommands.EditBatch(new GdrEditBatchRequest(path, parsed.Value!), TestActors.Person, () => loads++);

        Assert.False(result.Succeeded);
        Assert.Equal(1, loads);
        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, result.Refusal!.Code);
        Assert.Contains("nothing was staged", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);

        using var rowsDoc = JsonDocument.Parse(result.Refusal.Facts["rows"]);
        var rows = rowsDoc.RootElement.EnumerateArray().ToArray();
        Assert.Equal(4, rows.Length);
        Assert.Equal("changed", rows[0].GetProperty("status").GetString());
        Assert.Equal("unchanged", rows[1].GetProperty("status").GetString());
        Assert.Equal("refused", rows[2].GetProperty("status").GetString());
        Assert.Contains("GDR-999", rows[2].GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal("refused", rows[3].GetProperty("status").GetString());
        Assert.Contains("code block", rows[3].GetProperty("reason").GetString(), StringComparison.OrdinalIgnoreCase);

        // Confirm nothing was staged in the Draft.
        var asOf1 = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: PendingChanges.DraftName));
        if (asOf1.Succeeded)
            Assert.DoesNotContain("Valid edit that must not stage.",
                new GdrMarkdownView(asOf1.Value!, Path.GetFileNameWithoutExtension(path)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesDuplicateSectionsInSameBatch()
    {
        var path = CreateSeededProject(out _);
        var jsonl = string.Join("\n",
        [
            JsonSerializer.Serialize(new { section = "GDR-1", text = "First edit." }),
            JsonSerializer.Serialize(new { section = "GDR-1", text = "Second edit." }),
        ]);

        var parsed = GdrEditCommands.ParseEditBatch(jsonl);
        Assert.True(parsed.Succeeded, parsed.Refusal?.Message);
        var result = GdrEditCommands.EditBatch(new GdrEditBatchRequest(path, parsed.Value!), TestActors.Person);
        Assert.False(result.Succeeded);
        Assert.Contains("more than once", result.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsAmbiguousSectionRefusalInsteadOfNotFound()
    {
        var root = MachineScope.UniqueScratch("motif-gdr-edit-batch-ambig-");
        _roots.Add(root);
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        SeededGdrs.SeedDuplicateAbbreviation(cache);
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);

        var rows = new GdrEditBatchRowInput[]
        {
            new(1, "GDR-1", "Valid edit that must not stage."),
            new(2, "GDR-2", "Ambiguous section edit."),
        };
        var result = GdrEditCommands.EditBatch(new GdrEditBatchRequest(path, rows), TestActors.Person);

        Assert.False(result.Succeeded);
        using var rowsDoc = JsonDocument.Parse(result.Refusal!.Facts["rows"]);
        var parsedRows = rowsDoc.RootElement.EnumerateArray().ToArray();
        Assert.Equal("changed", parsedRows[0].GetProperty("status").GetString());
        Assert.Equal("refused", parsedRows[1].GetProperty("status").GetString());
        var reason = parsedRows[1].GetProperty("reason").GetString()!;
        Assert.DoesNotContain("was not found", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("more than one", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RollsBackWholeBatchWhenSectionMovedAfterBaselineCapture()
    {
        var path = CreateSeededProject(out _);
        // Move GDR-1 by renaming its abbreviation in the saved project after Baseline capture.
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var live = loader.LoadCacheForWrite(path, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(live.ActionHandlerAccessor, () =>
            {
                var gdr1 = SeededGdrs.Records(live).PossibilitiesOS
                    .First(item => item.Abbreviation.get_String(live.DefaultAnalWs).Text == "GDR-1");
                gdr1.Abbreviation.set_String(live.DefaultAnalWs, "GDR-1-MOVED");
            });
            loader.Save(live);
        }

        var rows = new GdrEditBatchRowInput[]
        {
            new(1, "GDR-3", "Valid edit that must not stage."),
            new(2, "GDR-1", "Moved section edit."),
        };
        var result = GdrEditCommands.EditBatch(new GdrEditBatchRequest(path, rows), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Contains("nothing was staged", result.Refusal!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RefusalCodes.GdrRecordMoved, result.Refusal.Code);
        Assert.True(result.Refusal.Facts.ContainsKey("rows"));
        var asOf3 = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-3", AsOf: PendingChanges.DraftName));
        if (asOf3.Succeeded)
            Assert.DoesNotContain("Valid edit that must not stage.",
                new GdrMarkdownView(asOf3.Value!, Path.GetFileNameWithoutExtension(path)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectApiCallerWithWhitespaceAroundSectionIdMatchesBaseline()
    {
        var path = CreateSeededProject(out _);
        var result = GdrEditCommands.EditBatch(
            new GdrEditBatchRequest(path, [new GdrEditBatchRowInput(1, "  GDR-1  ", "Trimmed edit.")]),
            TestActors.Person);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("changed", Assert.Single(result.Value!.Rows).Status);
    }

    [Fact]
    public void ParseEditBatchRejectsInvalidLinesAndMissingOrBothPayloadKeys()
    {
        Assert.False(GdrEditCommands.ParseEditBatch("").Succeeded);
        Assert.False(GdrEditCommands.ParseEditBatch("{\"section\":\"GDR-1\"}").Succeeded);
        Assert.False(GdrEditCommands.ParseEditBatch("{\"section\":\"GDR-1\",\"text\":\"a\",\"file\":\"b.md\"}").Succeeded);
        Assert.False(GdrEditCommands.ParseEditBatch("{\"section\":\"GDR-1\",\"file\":\"   \"}").Succeeded);
        Assert.False(GdrEditCommands.ParseEditBatch("{\"section\":\"GDR-1\",\"text\":\"a\",\"extra\":1}").Succeeded);
        Assert.False(GdrEditCommands.ParseEditBatch("{not-json}").Succeeded);

        var bomSpaced = GdrEditCommands.ParseEditBatch("\uFEFF   {\"section\":\"GDR-1\",\"text\":\"ok\"}");
        Assert.True(bomSpaced.Succeeded, bomSpaced.Refusal?.Message);
        Assert.Equal("GDR-1", Assert.Single(bomSpaced.Value!).Section);

        var badPath = GdrEditCommands.ParseEditBatch("{\"section\":\"GDR-1\",\"file\":\"\\u0000bad.md\"}");
        Assert.True(badPath.Succeeded, badPath.Refusal?.Message);
        Assert.NotNull(Assert.Single(badPath.Value!).ReadError);
    }

    [Fact]
    public void WarnsOnMissingObjectLinkInBatch()
    {
        var path = CreateSeededProject(out _);
        var missingGuid = Guid.NewGuid();
        var body1 = CurrentBody(path, "GDR-1");
        var end = body1.LastIndexOf("\n:::\n", StringComparison.Ordinal);
        var badBody = body1[..end] + $"\n\nSee [The causative](/objects/{missingGuid:D})." + body1[end..];
        var result = GdrEditCommands.EditBatch(
            new GdrEditBatchRequest(path, [new GdrEditBatchRowInput(1, "GDR-1", badBody)]),
            TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Contains(result.Value!.Warnings, w =>
            w.Contains(SIL.Motif.Contract.Responses.GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal) &&
            w.Contains("GDR-1", StringComparison.Ordinal) &&
            w.Contains(missingGuid.ToString("D"), StringComparison.Ordinal));
    }
}
