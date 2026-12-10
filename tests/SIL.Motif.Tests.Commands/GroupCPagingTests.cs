using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The unpaged reads of #398 slice C page every row once, each page within the 8 KB read budget.</summary>
public sealed class GroupCPagingTests
{
    /// <summary>Reads every page by cursor and returns the ids in order.</summary>
    private static List<string> Walk<T>(Func<string?, T> read, Func<T, IEnumerable<string>> ids, Func<T, string?> next, int expected, bool budget = true) where T : class
    {
        var all = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = read(cursor);
            Assert.True(!budget || ReadBudget.EmittedBytes(page) <= ReadBudget.Bytes, "a page exceeded the 8 KB read budget");
            all.AddRange(ids(page));
            cursor = next(page);
            Assert.True(++pages < 1000);
        } while (cursor is not null);
        Assert.True(pages > 1, "the seed should need more than one page");
        Assert.Equal(expected, all.Count);
        Assert.Equal(all.Distinct(), all);
        return all;
    }

    [Fact]
    public void EvidenceShowPagesEveryRecordOnce()
    {
        var rows = Enumerable.Range(0, 120).Select(index => new DecisionEvidenceRow("proposal-" + index.ToString("D4"), "label " + new string('l', 60),
            "op" + index, "AddAnalysis", "wordform:x", "tier-a", [], new Dictionary<string, string> { ["why"] = new string('w', 80) }, null)).ToArray();
        var whole = new DecisionEvidenceShowResponse("wordform:x", rows);
        Walk(cursor => ReadPaging.Fit(null, cursor, whole.Window).Value!, page => page.Records.Select(row => row.ProposalId), page => page.NextCursor, 120);
        Assert.Equal(7, ReadPaging.Fit(7, null, whole.Window).Value!.Records.Count);
    }

    [Fact]
    public void SourceWherePagesEveryPlaceOnce()
    {
        var places = Enumerable.Range(0, 400).Select(index => new SourcePlace("SRC" + index.ToString("D4") + new string('s', 40), "InContext", null)).ToArray();
        var whole = new SourceWhereResponse("MAT 5", places);
        Walk(cursor => ReadPaging.Fit(null, cursor, whole.Window).Value!, page => page.Places.Select(place => place.Source), page => page.NextCursor, 400);
    }

    [Fact]
    public void SourceListPagesEverySourceOnce()
    {
        var sources = Enumerable.Range(0, 120).Select(index => new SourceSummary("S" + index.ToString("D4"), "Source number " + index + new string('n', 60),
            "Paratext", "Active", "English", "MAT 1-28", [], "/some/folder/" + index, null)).ToArray();
        var whole = new SourceListResponse(sources);
        Walk(cursor => ReadPaging.Fit(null, cursor, whole.Window).Value!, page => page.Sources.Select(source => source.Id), page => page.NextCursor, 120);
    }

    [Fact]
    public void ActivityPagesEveryListAndTableRowOnce()
    {
        var folder = Path.Combine(Path.GetTempPath(), "activity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var lines = new List<string>();
            for (var tool = 0; tool < 150; tool++)
                for (var call = 0; call < 2; call++)
                    lines.Add(JsonSerializer.Serialize(new { tool = "tool" + tool.ToString("D3"), outcome = "ok", lane = "lane" + tool, session = "s" + tool, argHash = "h", ts = "2026-12-01T10:00:00Z" }));
            File.WriteAllLines(Path.Combine(folder, "calls-2026-12-01.jsonl"), lines);
            var read = ActivityQuery.Read(new ActivityRequest(folder), []);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.Equal(300, read.Value!.Total);
            var rows = Walk(cursor => ActivityQuery.Read(new ActivityRequest(folder, null, cursor), []).Value!, ActivityRows, page => page.NextCursor, read.Value.RowTotal);
            Assert.Equal(300, ActivityQuery.Read(new ActivityRequest(folder, 1), []).Value!.Total);
            Assert.Contains(rows, row => row.StartsWith("BySession ", StringComparison.Ordinal));
        }
        finally { Directory.Delete(folder, true); }
    }

    internal static IEnumerable<string> ActivityRows(ActivitySummary page) =>
        page.Repeats.Select(repeat => "Repeats " + repeat.Lane + " " + repeat.Tool)
            .Concat(page.NeverCalledVerbs.Select(verb => "Verbs " + verb))
            .Concat(page.NeverCalledDefaultTools.Select(tool => "Tools " + tool))
            .Concat(page.ByTool.Keys.Select(key => "ByTool " + key))
            .Concat(page.RefusalsByCode.Keys.Select(key => "Refusals " + key))
            .Concat(page.ByLane.Keys.Select(key => "ByLane " + key))
            .Concat(page.BySession.Keys.Select(key => "BySession " + key))
            .Concat(page.ByProfile.Keys.Select(key => "ByProfile " + key))
            .Concat(page.BySurface.Keys.Select(key => "BySurface " + key))
            .Concat(page.ByLaneTool.Keys.Select(key => "ByLaneTool " + key))
            .Concat(page.RepeatsByLaneHour.Keys.Select(key => "Hour " + key));

    [Fact]
    public void AnExplicitLimitIsExactAndABadCursorRefuses()
    {
        var whole = new SourceWhereResponse("MAT 5", Enumerable.Range(0, 30).Select(index => new SourcePlace("S" + index, "Later", null)).ToArray());
        Assert.Equal(5, ReadPaging.Fit(5, null, whole.Window).Value!.Places.Count);
        Assert.False(ReadPaging.Fit(null, "nonsense", whole.Window).Succeeded);
        Assert.False(ReadPaging.Fit(500, null, whole.Window).Succeeded);
    }
}
