using System.Text.Json.Nodes;
using SIL.Motif.Contract.Query.Subjects;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query.Subjects;

public sealed class SubjectEngineTests
{
    private static readonly SubjectDescriptor Things = new("things", "Thing", "Test things.",
    [
        new("id", SubjectColumnKind.Text, "The id."),
        new("name", SubjectColumnKind.Text, "The name."),
        new("size", SubjectColumnKind.Number, "The size."),
        new("tag", SubjectColumnKind.Multi, "The tags."),
        new("morph-type", SubjectColumnKind.Text, "The morph type."),
        new("extra", SubjectColumnKind.Text, "A preset.", Preset: true),
    ], ["id", "name", "size"], "id", "motif query things");

    private static SubjectRow Row(string id, string name, int size, string[] tags, string morph = "stem") => new(id,
        new Dictionary<string, JsonNode?>
        {
            ["id"] = id, ["name"] = name, ["size"] = size, ["tag"] = new JsonArray([.. tags.Select(t => (JsonNode)t)]),
            ["morph-type"] = morph, ["extra"] = "x",
        });

    private static readonly SubjectRow[] Rows =
    [
        Row("c", "cat", 3, ["a", "b"]), Row("a", "ant", 10, ["a"], "prefix"), Row("b", "bee", 7, [], "prefix"),
    ];

    private static JsonObject Read(SubjectQuery query)
    {
        var plan = SubjectEngine.Plan(Things, query);
        Assert.True(plan.Succeeded, plan.Refusal?.Message);
        var result = SubjectEngine.Run(plan.Value!, Rows);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return SubjectEngine.Page(plan.Value!, result.Value!, new JsonObject());
    }

    [Fact]
    public void RowsCarryTheDefaultColumnsUnderCamelCaseKeysInDefaultOrder()
    {
        var answer = Read(new SubjectQuery("things"));
        var rows = answer["rows"]!.AsArray();
        Assert.Equal(["a", "b", "c"], rows.Select(r => (string)r!["id"]!));
        Assert.Equal(["id", "name", "size"], rows[0]!.AsObject().Select(p => p.Key));
        Assert.Equal(3, (int)answer["total"]!);
    }

    [Fact]
    public void SelectReplacesTheDefaultAndAPresetAdds()
    {
        var answer = Read(new SubjectQuery("things", Select: "name,morph-type,+extra"));
        Assert.Equal(["name", "morphType", "extra"], answer["rows"]![0]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void WhereHasMatchesAMultiColumnAndSizeCompares()
    {
        Assert.Equal(["a", "c"], Read(new SubjectQuery("things", Where: "tag has b or size > 8"))["rows"]!.AsArray().Select(r => (string)r!["id"]!).OrderBy(x => x));
        Assert.Equal(["c"], Read(new SubjectQuery("things", Where: "tag has b"))["rows"]!.AsArray().Select(r => (string)r!["id"]!));
    }

    [Fact]
    public void GroupCountsRowsHavingCutsGroupsAndExamplesListRows()
    {
        var answer = Read(new SubjectQuery("things", Group: ["morph-type"], Having: "count > 1", Examples: 1));
        var groups = answer["groups"]!.AsArray();
        Assert.Single(groups);
        Assert.Equal("prefix", (string)groups[0]!["morphType"]!);
        Assert.Equal(2, (int)groups[0]!["count"]!);
        Assert.Single(groups[0]!["examples"]!.AsArray());
    }

    [Fact]
    public void AMultiColumnExplodesIntoOneGroupPerValue()
    {
        var groups = Read(new SubjectQuery("things", Group: ["tag"]))["groups"]!.AsArray();
        Assert.Equal([("a", 2), ("b", 1)], groups.Select(g => ((string)g!["tag"]!, (int)g["count"]!)));
    }

    [Fact]
    public void SortDescendingAndCursorPage()
    {
        var first = Read(new SubjectQuery("things", Sort: "size:desc", Limit: 2));
        Assert.Equal(["a", "b"], first["rows"]!.AsArray().Select(r => (string)r!["id"]!));
        var second = Read(new SubjectQuery("things", Sort: "size:desc", Limit: 2, Cursor: (string)first["nextCursor"]!));
        Assert.Equal(["c"], second["rows"]!.AsArray().Select(r => (string)r!["id"]!));
        Assert.Null(second["nextCursor"]);
    }

    [Theory]
    [InlineData("nope exists")]
    [InlineData("extra is x")]
    [InlineData("phon(a)")]
    public void ABadWhereIsRefusedWithTheColumns(string where)
    {
        var plan = SubjectEngine.Plan(Things, new SubjectQuery("things", Where: where));
        Assert.False(plan.Succeeded);
        Assert.StartsWith("query.", plan.Refusal!.Code);
    }

    [Fact]
    public void AGroupOnAPresetAndAHavingWithoutAGroupAreRefused()
    {
        Assert.False(SubjectEngine.Plan(Things, new SubjectQuery("things", Group: ["extra"])).Succeeded);
        Assert.False(SubjectEngine.Plan(Things, new SubjectQuery("things", Having: "count > 1")).Succeeded);
        Assert.False(SubjectEngine.Plan(Things, new SubjectQuery("things", Limit: 201)).Succeeded);
    }

    [Fact]
    public void TheBudgetCutsRowsAndKeepsTheHeaderAndTotal()
    {
        var many = Enumerable.Range(0, 200).Select(i => Row($"id{i:000}", new string('n', 100), i, [])).ToArray();
        var plan = SubjectEngine.Plan(Things, new SubjectQuery("things")).Value!;
        var result = SubjectEngine.Run(plan, many).Value!;
        var answer = SubjectEngine.Page(plan, result, new JsonObject { ["state"] = "baseline" });
        Assert.Equal("baseline", (string)answer["state"]!);
        Assert.Equal(200, (int)answer["total"]!);
        Assert.True(ReadBudget.EmittedBytes(answer) + ReadBudget.EnvelopeReserve <= ReadBudget.Bytes);
        Assert.InRange(answer["rows"]!.AsArray().Count, 1, 199);
        Assert.Null(answer["truncated"]);
        Assert.Equal(SIL.Motif.Contract.Responses.ResultPaging.Cursor(answer["rows"]!.AsArray().Count), answer["nextCursor"]!.ToString());
    }

    [Fact]
    public void ColumnFlagsGovernSelectFilterGroupAndSort()
    {
        var subject = new SubjectDescriptor("flagged", "Item", "Flagged test.",
        [
            new("id", SubjectColumnKind.Text, "Id."),
            new("filter-only", SubjectColumnKind.Text, "Filter and group only.", Selectable: false, Sortable: false),
            new("row-only", SubjectColumnKind.Text, "Select only.", Filterable: false, Groupable: false, Sortable: false),
            new("placeholder:n", SubjectColumnKind.Text, "Template.", Selectable: false, Sortable: false, Template: true),
        ], ["id"], "id", "motif query flagged");

        Assert.Equal(["id", "row-only"], subject.Selectable.Select(c => c.Name));
        Assert.Equal(["id", "filter-only", "placeholder:n"], subject.Filterable.Select(c => c.Name));
        Assert.Equal(["id", "filter-only", "placeholder:n"], subject.Groupable.Select(c => c.Name));
        Assert.Equal(["id"], subject.Sortable.Select(c => c.Name));

        Assert.False(SubjectEngine.Plan(subject, new SubjectQuery("flagged", Select: "filter-only")).Succeeded);
        Assert.False(SubjectEngine.Plan(subject, new SubjectQuery("flagged", Where: "row-only is x")).Succeeded);
        Assert.False(SubjectEngine.Plan(subject, new SubjectQuery("flagged", Group: ["row-only"])).Succeeded);
        Assert.False(SubjectEngine.Plan(subject, new SubjectQuery("flagged", Sort: "row-only")).Succeeded);
        Assert.False(SubjectEngine.Plan(subject, new SubjectQuery("flagged", Where: "placeholder:n is x")).Succeeded);
        Assert.True(SubjectEngine.Plan(subject, new SubjectQuery("flagged", Where: "filter-only is x", Group: ["filter-only"], Select: "id,row-only")).Succeeded);
    }

    [Fact]
    public void DateColumnsFilterWithBeforeAfterAndComparisonsAndRejectTextColumns()
    {
        var subject = new SubjectDescriptor("dated", "Item", "Dated test.",
        [
            new("id", SubjectColumnKind.Text, "Id."),
            new("created", SubjectColumnKind.Date, "Created UTC."),
        ], ["id", "created"], "created", "motif query dated");
        SubjectRow DatedRow(string id, string created) => new(id, new Dictionary<string, JsonNode?> { ["id"] = id, ["created"] = created });
        var rows = new[]
        {
            DatedRow("a", "2026-01-10T08:00:00Z"),
            DatedRow("b", "2026-02-15T12:00:00Z"),
            DatedRow("c", "2026-03-20T18:30:00Z"),
        };

        string[] Match(string where, string? sort = null)
        {
            var plan = SubjectEngine.Plan(subject, new SubjectQuery("dated", Where: where, Sort: sort));
            Assert.True(plan.Succeeded, plan.Refusal?.Message);
            var run = SubjectEngine.Run(plan.Value!, rows);
            Assert.True(run.Succeeded, run.Refusal?.Message);
            return [.. run.Value!.Rows.Select(row => row.Id)];
        }

        Assert.Equal(["b", "c"], Match("created after 2026-01-10T08:00:00Z"));
        Assert.Equal(["a", "b"], Match("created before 2026-03-20"));
        Assert.Equal(["b", "c"], Match("created >= 2026-02-15T12:00:00Z"));
        Assert.Equal(["a", "b"], Match("created <= 2026-02-15T12:00:00Z"));
        Assert.Equal(["c", "b", "a"], Match("created > 2025-12-31", "created:desc"));
        Assert.Equal(["a"], Match("created < \"2026-02-15T12:00:00Z\""));

        var wrongType = SubjectEngine.Run(SubjectEngine.Plan(subject, new SubjectQuery("dated", Where: "id after 2026-01-01")).Value!, rows);
        Assert.False(wrongType.Succeeded);
        Assert.Equal("query.op-type-mismatch", wrongType.Refusal!.Code);
    }
}
