using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary><c>query &lt;subject&gt;</c> pages as every other read does: no <c>--limit</c> fills the size budget, and <c>--limit N</c> returns exactly N rows.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class SubjectLimitPagingTests(PristineProjectFixture pristine)
{
    private readonly string _file = pristine.CopyProjectFile();

    private JsonObject Run(string subject, string? select, int? limit, string? cursor = null) =>
        SubjectQueryCommand.Run(new SubjectQueryRequest(null, subject, "file:" + _file, Select: select, Limit: limit, Cursor: cursor), TestActors.Person).Value!;

    [Fact]
    public void NoLimitFillsThePageWithEveryRowThatFitsTheBudget()
    {
        var page = Run("objects", "id", null);
        var total = page["total"]!.GetValue<int>();
        var rows = ((JsonArray)page["rows"]!).Count;
        Assert.True(total > 3, "the project needs a few entries");
        Assert.Equal(Math.Min(total, ResultPagingMax), rows);
        Assert.Null(page["truncated"]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(page.ToJsonString()) <= ReadBudget.Bytes);
    }

    private const int ResultPagingMax = 200;

    [Fact]
    public void ALimitReturnsExactlyThatManyRowsAndACursorForTheRest()
    {
        var page = Run("objects", "id", 3);
        Assert.Equal(3, ((JsonArray)page["rows"]!).Count);
        Assert.NotNull(page["nextCursor"]);
        Assert.Null(page["truncated"]);
        var next = Run("objects", "id", 3, page["nextCursor"]!.GetValue<string>());
        Assert.NotEqual(page["rows"]![0]!["id"]!.GetValue<string>(), next["rows"]![0]!["id"]!.GetValue<string>());
    }
}
