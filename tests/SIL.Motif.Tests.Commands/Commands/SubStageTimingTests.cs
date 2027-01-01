using System.Text.Json;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class SubStageTimingTests
{
    [Fact]
    public void CostTallyAccumulatesLoadsAndStagesAndRestoresOuterScope()
    {
        using var outer = CostTally.Start();
        CostTally.RecordProjectLoad(TimeSpan.TicksPerSecond);
        CostTally.Time("store-read", () => { });
        using (var inner = CostTally.Start())
        {
            CostTally.RecordProjectLoad(TimeSpan.TicksPerSecond / 2);
            CostTally.RecordStage("xml-save", TimeSpan.TicksPerSecond / 4);
            Assert.Equal(1, inner.ProjectLoads);
            Assert.True(inner.SnapshotStages().ContainsKey("liblcm-load"));
            Assert.True(inner.SnapshotStages().ContainsKey("xml-save"));
        }

        Assert.Same(outer, CostTally.Current);
        Assert.Equal(1, outer.ProjectLoads);
        var stages = outer.SnapshotStages();
        Assert.True(stages.ContainsKey("liblcm-load"));
        Assert.True(stages.ContainsKey("store-read"));
        Assert.False(stages.ContainsKey("xml-save"));
        Assert.Contains("projectLoads 1", outer.Describe());
    }

    [Fact]
    public void ApplyPendingResultEmitsAdditiveTimingsOnlyWhenSet()
    {
        var receipt = new ApplyProjection("proposal/one", false, "Applied", [], "sha256:effect",
            new AppliedLogEntrySummary("proposal/one", "2026-01-01", "Motif", "sha256:intent", "person", ""));
        var without = ProjectionJson.Serialize(ApplyPendingResult.AppliedWith(receipt, "Applied one change."));
        using (var doc = JsonDocument.Parse(without))
            Assert.False(doc.RootElement.TryGetProperty("timings", out _));

        var withTimings = ApplyPendingResult.AppliedWith(receipt, "Applied one change.") with
        {
            Timings = new ApplyTimings(12.345, 3, new Dictionary<string, double>
            {
                ["lock-wait"] = 0.012,
                ["liblcm-load"] = 8.5,
                ["xml-save"] = 2.1,
            }),
        };
        var rendered = ProjectionJson.Serialize(withTimings);
        using var docWith = JsonDocument.Parse(rendered);
        var timings = docWith.RootElement.GetProperty("timings");
        Assert.Equal(12.345, timings.GetProperty("totalSeconds").GetDouble());
        Assert.Equal(3, timings.GetProperty("projectLoads").GetInt32());
        Assert.Equal(8.5, timings.GetProperty("stages").GetProperty("liblcm-load").GetDouble());

        var roundTripped = JsonSerializer.Deserialize<ApplyPendingResult>(rendered,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(3, roundTripped.Timings!.ProjectLoads);
        Assert.Equal(2.1, roundTripped.Timings.Stages["xml-save"]);
    }

    [Fact]
    public void TrialPhaseEmitsSubStageTimingsAndProjectLoadsOnlyWhenSet()
    {
        var plain = ProjectionJson.Serialize(new TrialPhase(TrialPhaseNames.ParseAfter, 5.0));
        using (var doc = JsonDocument.Parse(plain))
        {
            Assert.False(doc.RootElement.TryGetProperty("projectLoads", out _));
            Assert.False(doc.RootElement.TryGetProperty("stages", out _));
        }

        var prequeue = new TrialPhase(TrialPhaseNames.CliPrequeue, 20.5)
        {
            ProjectLoads = 8,
            Stages = new Dictionary<string, double>
            {
                ["store-open"] = 0.4,
                ["liblcm-load"] = 14.2,
                ["review-capture"] = 5.9,
            },
        };
        var json = ProjectionJson.Serialize(prequeue);
        using var docWith = JsonDocument.Parse(json);
        Assert.Equal(8, docWith.RootElement.GetProperty("projectLoads").GetInt32());
        Assert.Equal(14.2, docWith.RootElement.GetProperty("stages").GetProperty("liblcm-load").GetDouble());
    }

    [Fact]
    public void FileDigestMemoCachesWithinScopeAndInvalidatesOnWrite()
    {
        var root = MachineScope.Scratch(nameof(SubStageTimingTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "sample.fwdata");
        try
        {
            File.WriteAllText(path, "alpha");
            byte[] first;
            using (var memo = FileDigestMemo.Start())
            {
                first = FileDigestMemo.HashFileBytes(path);
                // Same length and timestamp kept artificially to verify memo hit.
                var stamp = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, "bravo");
                File.SetLastWriteTimeUtc(path, stamp);
                var cached = FileDigestMemo.HashFileBytes(path);
                Assert.Equal(first, cached);

                FileDigestMemo.Invalidate(path);
                var refreshed = FileDigestMemo.HashFileBytes(path);
                Assert.NotEqual(first, refreshed);
            }
            // Outside scope always hashes live bytes directly.
            var outside = FileDigestMemo.HashFileBytes(path);
            Assert.NotEqual(first, outside);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CostTallyTracksParserWorkMergesIntoOuterAndExcludesInnerCounts()
    {
        using var outer = CostTally.Start();
        outer.AddParserProcess();
        outer.AddScreen(100, 2);
        IReadOnlyDictionary<string, long>? beforeCounts;
        using (var inner = CostTally.Start(mergeIntoOuter: true))
        {
            inner.AddParserProcess();
            inner.AddWordsParsed(7);
            beforeCounts = inner.SnapshotParserCounts();
        }

        Assert.Equal(2, outer.ParserProcesses);
        Assert.Equal(7, outer.WordsParsed);
        Assert.Equal(100, outer.WordsScreened);
        Assert.Equal(2, outer.ScreenQueries);
        var prequeueOnly = outer.SnapshotParserCounts(beforeCounts)!;
        Assert.Equal(1, prequeueOnly[CostTally.ParserProcessesKey]);
        Assert.Equal(0, prequeueOnly[CostTally.WordsParsedKey]);
        Assert.Equal(100, prequeueOnly[CostTally.WordsScreenedKey]);
        Assert.Equal(2, prequeueOnly[CostTally.ScreenQueriesKey]);
        Assert.Contains("parserProcesses 2, wordsParsed 7, wordsScreened 100, screenQueries 2", outer.Describe());

        var rendered = SIL.Motif.Commands.TrialPhaseTable.Render(
            [new TrialPhase(TrialPhaseNames.ParseBefore, 1.25) { Counts = beforeCounts }]);
        Assert.Contains("parserProcesses=1", rendered);
        Assert.Contains("wordsParsed=7", rendered);
    }
}
