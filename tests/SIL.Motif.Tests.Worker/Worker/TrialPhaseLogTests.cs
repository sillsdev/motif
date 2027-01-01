using System.Text.Json;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>Pins the Trial receipt's phase list: stable names, every phase present, and old receipts still reading.</summary>
public sealed class TrialPhaseLogTests
{
    [Fact]
    public void ASnapshotListsEveryPhaseInOrderAndNotesThoseThatDidNotRun()
    {
        var log = new TrialPhaseLog();
        log.AddRange([new TrialPhase(TrialPhaseNames.CliPrequeue, 1.5), new TrialPhase(TrialPhaseNames.ParseBefore, 0.2) { Note = TrialPhaseNames.Reused }]);
        log.Add(TrialPhaseNames.ParseAfter, 2);
        log.Add(TrialPhaseNames.ParseAfter, 3);

        var snapshot = log.Snapshot();

        Assert.Equal(TrialPhaseNames.All, snapshot.Select(phase => phase.Name));
        Assert.Contains(TrialPhaseNames.Setup, TrialPhaseNames.All);
        Assert.Contains(TrialPhaseNames.ReuseCheck, TrialPhaseNames.All);
        Assert.Contains(TrialPhaseNames.Commit, TrialPhaseNames.All);
        Assert.Equal(5, snapshot.Single(phase => phase.Name == TrialPhaseNames.ParseAfter).Seconds);
        Assert.Equal(TrialPhaseNames.Reused, snapshot.Single(phase => phase.Name == TrialPhaseNames.ParseBefore).Note);
        Assert.Equal(TrialPhaseNames.NotRun, snapshot.Single(phase => phase.Name == TrialPhaseNames.Cleanup).Note);
    }

    [Fact]
    public void ASummedPhaseKeepsEveryRunsNote()
    {
        var log = new TrialPhaseLog();
        log.Add(TrialPhaseNames.ParserOverlap, 1, "small job=a words=3");
        log.Add(TrialPhaseNames.ParserOverlap, 2, "small job=b words=9");

        var phase = log.Snapshot().Single(item => item.Name == TrialPhaseNames.ParserOverlap);

        Assert.Equal(3, phase.Seconds);
        Assert.Equal("small job=a words=3; small job=b words=9", phase.Note);
    }

    [Fact]
    public void AReceiptWithoutPhasesStillReads()
    {
        var record = JsonSerializer.Deserialize<TrialRecord>("{}", SIL.Motif.Contract.MotifJson.CreateOptions());
        Assert.Null(record?.Phases);
    }

    [Fact]
    public void AddRangePreservesProjectLoadsAndStagesThroughSnapshotJson()
    {
        var stages = new Dictionary<string, double>
        {
            ["store-open"] = 0.412,
            ["liblcm-load"] = 14.25,
            ["review-capture"] = 5.9,
        };
        var log = new TrialPhaseLog();
        log.AddRange(
        [
            new TrialPhase(TrialPhaseNames.CliPrequeue, 20.562)
            {
                Detail = "store opens 2",
                ProjectLoads = 8,
                Stages = stages,
            },
            new TrialPhase(TrialPhaseNames.ParseBefore, 1.2) { Reason = "grammar changed" },
        ]);

        var json = JsonSerializer.Serialize(log.Snapshot());
        using var document = JsonDocument.Parse(json);
        var prequeue = document.RootElement.EnumerateArray()
            .Single(element => element.GetProperty("name").GetString() == TrialPhaseNames.CliPrequeue);
        Assert.Equal(8, prequeue.GetProperty("projectLoads").GetInt32());
        Assert.Equal(14.25, prequeue.GetProperty("stages").GetProperty("liblcm-load").GetDouble());
        Assert.Equal("store opens 2", prequeue.GetProperty("detail").GetString());

        var parseBefore = document.RootElement.EnumerateArray()
            .Single(element => element.GetProperty("name").GetString() == TrialPhaseNames.ParseBefore);
        Assert.Equal("grammar changed", parseBefore.GetProperty("reason").GetString());
        Assert.False(parseBefore.TryGetProperty("projectLoads", out _));
        Assert.False(parseBefore.TryGetProperty("stages", out _));
        Assert.False(parseBefore.TryGetProperty("counts", out _));
    }

    [Fact]
    public void ReportPublishPreservesStagesAndCountsThroughSnapshotJson()
    {
        var publish = new TrialPhaseLog();
        publish.Add(TrialPhaseNames.Load, 0.1234);
        publish.Add(TrialPhaseNames.Classify, 0.4567);
        publish.AddCount(TrialPhaseNames.ReportPublish, "rows", 93);
        publish.AddCount(TrialPhaseNames.ReportPublish, "statements", 11);
        publish.AddCount(TrialPhaseNames.ReportPublish, "casesRead", 10);
        publish.AddCount(TrialPhaseNames.ReportPublish, "readingsBuilt", 0);

        var log = new TrialPhaseLog();
        log.Add(TrialPhaseNames.ReportPublish, 0.6);
        log.SetDetails(TrialPhaseNames.ReportPublish,
            publish.SnapshotStages(TrialPhaseNames.Refresh),
            publish.SnapshotCounts(TrialPhaseNames.ReportPublish));

        var json = JsonSerializer.Serialize(log.Snapshot());
        using var document = JsonDocument.Parse(json);
        var reportPublish = document.RootElement.EnumerateArray()
            .Single(element => element.GetProperty("name").GetString() == TrialPhaseNames.ReportPublish);
        Assert.Equal(0.123, reportPublish.GetProperty("stages").GetProperty("load").GetDouble());
        Assert.Equal(0.457, reportPublish.GetProperty("stages").GetProperty("classify").GetDouble());
        Assert.Equal(93, reportPublish.GetProperty("counts").GetProperty("rows").GetInt64());
        Assert.Equal(11, reportPublish.GetProperty("counts").GetProperty("statements").GetInt64());
        Assert.Equal(10, reportPublish.GetProperty("counts").GetProperty("casesRead").GetInt64());
        Assert.Equal(0, reportPublish.GetProperty("counts").GetProperty("readingsBuilt").GetInt64());
    }
}
