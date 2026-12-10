using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ActivityQueryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-activity-" + Guid.NewGuid().ToString("N"));

    public ActivityQueryTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void SummarizeCountsCallsErrorsRefusalsByCodeAndFollowedAndIgnoredNext()
    {
        ActivityCall[] calls =
        [
            new("motif_overview", true, "baseline.missing", null),
            new("motif_capture_baseline", false, null, true),
            new("motif_add_phoneme", true, "tool.missing-argument", false),
            new("motif_add_phoneme", true, "tool.missing-argument", false),
        ];

        var summary = ActivityQuery.Summarize(calls);

        Assert.Equal(4, summary.Total);
        Assert.Equal(3, summary.Errors);
        Assert.Equal(1, summary.FollowedNext);
        Assert.Equal(2, summary.IgnoredNext);
        Assert.Equal(new[] { "motif_add_phoneme", "motif_capture_baseline", "motif_overview" }, summary.ByTool.Keys);
        Assert.Equal(2, summary.ByTool["motif_add_phoneme"]);
        Assert.Equal(new[] { "baseline.missing", "tool.missing-argument" }, summary.RefusalsByCode.Keys);
        Assert.Equal(2, summary.RefusalsByCode["tool.missing-argument"]);
    }

    [Fact]
    public void SummarizeSplitsByLaneSessionAndProfileAndCountsCallsWithNoLane()
    {
        var summary = ActivityQuery.Summarize(
        [
            new("t", false, null, null, "tam", "s1", "builtin"),
            new("t", false, null, null, "tam", "s1", "builtin"),
            new("t", false, null, null, "swh", "s2"),
            new("t", false, null, null),
        ]);

        Assert.Equal(2, summary.ByLane["tam"]);
        Assert.Equal(1, summary.ByLane["swh"]);
        Assert.Equal(2, summary.BySession["s1"]);
        Assert.Equal(2, summary.ByProfile["unknown"]);
        Assert.Equal(2, summary.ByProfile["builtin"]);
        Assert.Equal(1, summary.NoLane);
    }

    [Fact]
    public void ReadTakesLaneSessionAndProfileFromALineAndCallsAnOldLineUnknown()
    {
        var path = Path.Combine(_root, "calls-2026-01-01.jsonl");
        File.WriteAllLines(path,
        [
            "{\"tool\":\"a\",\"outcome\":\"ok\",\"lane\":\"tam\",\"session\":\"s1\",\"profile\":\"p\"}",
            "{\"tool\":\"b\",\"outcome\":\"ok\"}",
        ]);

        var summary = ActivityQuery.Read(new ActivityRequest(path)).Value!;

        Assert.Equal(1, summary.ByLane["tam"]);
        Assert.Equal(1, summary.ByLane["unknown"]);
        Assert.Equal(1, summary.BySession["unknown"]);
        Assert.Equal(1, summary.ByProfile["p"]);
        Assert.Equal(1, summary.NoLane);
    }

    [Fact]
    public void ReadSummarizesTheLinesOfACallLogAndSkipsLinesItCannotRead()
    {
        var path = Path.Combine(_root, "calls-2026-01-01.jsonl");
        File.WriteAllLines(path,
        [
            "{\"tool\":\"motif_overview\",\"outcome\":\"user_error\",\"code\":\"baseline.missing\"}",
            "not json",
            string.Empty,
            "{\"tool\":\"motif_capture_baseline\",\"outcome\":\"ok\",\"followedPrev\":true}",
        ]);

        var outcome = ActivityQuery.Read(new ActivityRequest(path));

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.Value!.Total);
        Assert.Equal(1, outcome.Value.Errors);
        Assert.Equal(1, outcome.Value.FollowedNext);
        Assert.Equal(0, outcome.Value.IgnoredNext);
        Assert.Equal(1, outcome.Value.RefusalsByCode["baseline.missing"]);
    }

    [Fact]
    public void ReadAcceptsTheFolderOfDayFiles()
    {
        File.WriteAllText(Path.Combine(_root, "calls-2026-01-01.jsonl"), "{\"tool\":\"a\",\"outcome\":\"ok\"}\n");
        File.WriteAllText(Path.Combine(_root, "calls-2026-01-02.jsonl"), "{\"tool\":\"b\",\"outcome\":\"ok\"}\n");

        Assert.Equal(2, ActivityQuery.Read(new ActivityRequest(_root)).Value!.Total);
    }

    [Fact]
    public void ReadRefusesALogThatIsNotThere()
    {
        var outcome = ActivityQuery.Read(new ActivityRequest(Path.Combine(_root, "absent.jsonl")));

        Assert.False(outcome.Succeeded);
        Assert.Equal("activity.log-unreadable", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, outcome.Refusal.Reason);
    }

    private string LaneSample()
    {
        var path = Path.Combine(_root, "calls-2026-12-02-sample.jsonl");
        using var stream = typeof(ActivityQueryTests).Assembly.GetManifestResourceStream("CallLog.calls-lane-sample.jsonl")!;
        using var file = File.Create(path);
        stream.CopyTo(file);
        return path;
    }

    [Fact]
    public void ReadOfARealLaneLogSplitsByLaneSurfaceAndSpanAndCountsRepeatsPerLaneAndTool()
    {
        var summary = ActivityQuery.Read(new ActivityRequest(LaneSample())).Value!;

        Assert.Equal(17, summary.Total);
        Assert.Equal(16, summary.ByLane["swh"]);
        Assert.Equal(1, summary.ByLane["sme"]);
        Assert.Equal(0, summary.NoLane);
        Assert.Equal(17, summary.BySurface["cli"]);
        Assert.Equal(8, summary.ByLaneTool["swh"]["proposal trial export"]);
        Assert.True(summary.First < summary.Last);
        var export = Assert.Single(summary.Repeats, repeat => repeat.Tool == "proposal trial export");
        Assert.Equal(("swh", 8, 4, 4), (export.Lane, export.Calls, export.DistinctArguments, export.Repeated));
        Assert.Equal(summary.Repeats.Sum(repeat => repeat.Repeated), summary.RepeatedCalls);
        Assert.Equal(summary.RepeatedCalls, summary.RepeatsByLaneHour.Values.Sum());
        Assert.StartsWith("swh 2026-", summary.RepeatsByLaneHour.Keys.First());
    }

    [Fact]
    public void OneLaneWhoseToolTableIsOverTheReadBudgetHasItsToolsCutAndCounted()
    {
        var path = Path.Combine(_root, "calls-2026-01-02.jsonl");
        File.WriteAllLines(path, Enumerable.Range(0, 600).Concat([599, 599]).Select(index =>
            "{\"tool\":\"motif_tool_with_a_long_name_" + index.ToString("D4") + "\",\"outcome\":\"ok\",\"lane\":\"swh\"}"));

        var pages = new List<ActivitySummary>();
        string? cursor = null;
        do
        {
            var page = ActivityQuery.Read(new ActivityRequest(path, null, cursor), []).Value!;
            pages.Add(page);
            cursor = page.NextCursor;
        } while (cursor is not null);

        var cut = Assert.Single(pages, page => page.NotShown is not null);
        Assert.Single(cut.ByLaneTool);
        Assert.Contains("motif_tool_with_a_long_name_0599", cut.ByLaneTool["swh"].Keys);
        Assert.Contains("--limit 1", cut.NextStep);
        Assert.Equal(600, cut.ByLaneTool["swh"].Count + cut.NotShown!["byLaneTool"]);
        Assert.All(pages, page => Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(page) + SIL.Motif.Contract.Query.Subjects.ReadBudget.EnvelopeReserve <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes));
    }

    [Fact]
    public void ReadListsReleasedVerbsAndDefaultToolsNoCallNamedUnderEitherNameAndLeavesCalledOnesOut()
    {
        var path = Path.Combine(_root, "calls-2026-01-01.jsonl");
        File.WriteAllLines(path,
        [
            "{\"tool\":\"proposal trial export\",\"outcome\":\"ok\"}",
            "{\"tool\":\"motif_overview\",\"outcome\":\"ok\"}",
        ]);

        var verbs = new List<string>();
        var tools = new List<string>();
        string? cursor = null;
        do
        {
            var page = ActivityQuery.Read(new ActivityRequest(path, 200, cursor), ["motif_overview", "motif_proposals"]).Value!;
            verbs.AddRange(page.NeverCalledVerbs);
            tools.AddRange(page.NeverCalledDefaultTools);
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.DoesNotContain("proposal trial export", verbs);
        Assert.DoesNotContain("overview", verbs);
        Assert.Contains("warnings", verbs);
        Assert.Equal(["motif_proposals"], tools);
    }

    [Fact]
    public void SummarizeFlagsPagedCallsAndTreatsALineWithNoArgumentHashAsNotRepeating()
    {
        var at = DateTimeOffset.Parse("2026-12-01T02:00:00Z");
        var summary = ActivityQuery.Summarize(
        [
            new("t", false, null, null, "swh", ArgHash: "a", At: at, Paged: true),
            new("t", false, null, null, "swh", ArgHash: "a", At: at.AddMinutes(1), Paged: true),
            new("t", false, null, null, "swh", At: at.AddMinutes(2)),
            new("t", false, null, null, "swh", At: at.AddMinutes(3)),
        ]);

        var repeat = Assert.Single(summary.Repeats);
        Assert.Equal((2, 1, 1, 2), (repeat.Calls, repeat.DistinctArguments, repeat.Repeated, repeat.Paged));
        Assert.Equal(1, summary.RepeatsByLaneHour["swh 2026-12-01T02"]);
    }
}
