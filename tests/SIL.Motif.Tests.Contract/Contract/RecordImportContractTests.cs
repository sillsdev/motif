using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public sealed class RecordImportContractTests
{
    private static readonly JsonSchema Schema = CreateValidator();

    [Theory]
    [InlineData("request")]
    [InlineData("dry-run")]
    [InlineData("summary")]
    [InlineData("dry-run-paged")]
    [InlineData("draft")]
    [InlineData("dir-dry-run")]
    [InlineData("dir-draft")]
    [InlineData("dir-review")]
    public void GoldenConformsToTheClosedSchema(string name)
    {
        var golden = ReadGolden(name);
        var evaluated = Schema.Evaluate(JsonSerializer.SerializeToElement(golden), new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(evaluated.IsValid, JsonSerializer.Serialize(evaluated));
        if (name != "request")
        {
            var response = ProjectionJson.Deserialize<RecordImportResponse>(golden.ToJsonString());
            Assert.True(JsonNode.DeepEquals(golden, JsonNode.Parse(ProjectionJson.Serialize(response))));
        }
    }

    [Fact]
    public void TheRequestTypeCarriesExactlyTheSchemasMembers()
    {
        var request = ProjectionJson.Deserialize<RecordImportRequest>(ReadGolden("request").ToJsonString())!;
        Assert.Equal("import-1", request.DraftName);
        Assert.True(JsonNode.DeepEquals(ReadGolden("request"), JsonNode.Parse(ProjectionJson.Serialize(request))));
    }

    [Fact]
    public void AnAlreadyAppliedDryRunValidatesAgainstTheSchema()
    {
        var response = ProjectionJson.Deserialize<RecordImportResponse>(ReadGolden("dry-run").ToJsonString())! with { AlreadyApplied = true };
        var json = ProjectionJson.Serialize(response);
        JsonAssert.HasMember(json, "alreadyApplied", true);
        var evaluated = Schema.Evaluate(JsonSerializer.SerializeToElement(JsonNode.Parse(json)!), new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(evaluated.IsValid, JsonSerializer.Serialize(evaluated));
    }

    [Fact]
    public void UnknownMembersUnregisteredCodesAndAnUnstagedDraftNameAreRejected()
    {
        var response = ReadGolden("dry-run");
        response["applied"] = false;
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);

        response = ReadGolden("dry-run");
        response["refusals"]![0]!["code"] = "record-import.invented";
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);

        response = ReadGolden("dry-run");
        response["draftName"] = "import-1";
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);

        response = ReadGolden("draft");
        response.AsObject().Remove("proposalId");
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);

        var request = ReadGolden("request");
        request["page"] = 0;
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(request)).IsValid);
    }

    [Fact]
    public void AFolderSummaryListsNoRowsAndAPageAtMostTwoHundredRows()
    {
        Assert.Equal(25, RecordImportPaging.PageSize);
        Assert.Equal(32768, RecordImportPaging.PageBytes);
        var response = ReadGolden("dir-dry-run");
        response["dir"]!["firstRefused"] = new JsonArray();
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);

        response = ReadGolden("dir-draft");
        var files = response["files"]!.AsArray();
        for (var index = 0; index < 200; index++) files.Add(files[0]!.DeepClone());
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);
    }

    [Fact]
    public void ASummaryTallyNamesItsCountsAndRejectsAnythingElse()
    {
        var response = ReadGolden("summary");
        Assert.Equal(2048, RecordImportPaging.SummaryBytes);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(response.ToJsonString()) < RecordImportPaging.SummaryBytes);
        response["changesByField"]!["items"]![0]!["count"] = 0;
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);
        response = ReadGolden("summary");
        response["refusalsByCode"]!["extra"] = 1;
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);
    }

    [Fact]
    public void AFolderReviewListsAtMostThreeRowsOfEachKind()
    {
        Assert.Equal(3, RecordImportPaging.SummaryReviewRows);
        var response = ReadGolden("dir-review");
        var homographs = response["dir"]!["review"]!["firstHomographs"]!.AsArray();
        Assert.Equal(RecordImportPaging.SummaryReviewRows, homographs.Count);
        homographs.Add(homographs[0]!.DeepClone());
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);

        response = ReadGolden("dir-review");
        response["dir"]!["review"]!["extra"] = 1;
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(ReadGolden("dir-review").ToJsonString()) < RecordImportPaging.SummaryBytes * 2);
    }

    [Fact]
    public void ARequestNamesAFileOrAFolderButNotBoth()
    {
        var request = JsonNode.Parse("""{"projectPath":"P.fwdata","dirPath":"folder","draftName":"d","source":"s"}""")!;
        Assert.True(Schema.Evaluate(JsonSerializer.SerializeToElement(request)).IsValid);
        request["filePath"] = "a.md";
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(request)).IsValid);
        request.AsObject().Remove("filePath");
        request.AsObject().Remove("dirPath");
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(request)).IsValid);
    }

    [Fact]
    public void ThePagesAreBoundedToTwoHundredEntries()
    {
        var response = ReadGolden("dry-run");
        var rows = response["refusals"]!.AsArray();
        for (var index = 0; index < 201; index++)
            rows.Add(rows[0]!.DeepClone());
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(response)).IsValid);
    }

    [Fact]
    public void AnIncompleteResponseValidatesAgainstTheSchemaAndRejectsMalformedEntries()
    {
        var withOptional = ProjectionJson.Deserialize<RecordImportResponse>(ReadGolden("summary").ToJsonString())! with
        {
            Incomplete = new RecordImportIncomplete(1,
                [new RecordImportIncompleteRecord("new.md", "-AAAAAAAAAAAAAAAAAAAAAA", 2, ["senses", "examples"])]),
        };
        var withOptionalJson = ProjectionJson.Serialize(withOptional);
        var node = JsonNode.Parse(withOptionalJson)!;
        Assert.True(Schema.Evaluate(JsonSerializer.SerializeToElement(node), new EvaluationOptions { OutputFormat = OutputFormat.List }).IsValid,
            withOptionalJson);
        Assert.True(JsonNode.DeepEquals(node, JsonNode.Parse(ProjectionJson.Serialize(ProjectionJson.Deserialize<RecordImportResponse>(withOptionalJson)))));

        var withoutOptional = withOptional with
        {
            Incomplete = new RecordImportIncomplete(1, [new RecordImportIncompleteRecord("new.md", null, 1)]),
        };
        var withoutOptionalJson = ProjectionJson.Serialize(withoutOptional);
        Assert.True(Schema.Evaluate(JsonSerializer.SerializeToElement(JsonNode.Parse(withoutOptionalJson)!),
            new EvaluationOptions { OutputFormat = OutputFormat.List }).IsValid, withoutOptionalJson);

        var bad = node.DeepClone();
        bad["incomplete"]!["count"] = 0;
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(bad)).IsValid);

        bad = node.DeepClone();
        bad["incomplete"]!["first"]![0]!["path"] = "";
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(bad)).IsValid);

        bad = node.DeepClone();
        bad["incomplete"]!["first"]![0]!["missing"] = new JsonArray("a", "b", "c", "d");
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(bad)).IsValid);

        bad = node.DeepClone();
        bad["incomplete"]!["extra"] = true;
        Assert.False(Schema.Evaluate(JsonSerializer.SerializeToElement(bad)).IsValid);
    }

    [Fact]
    public void IncompleteNewHandlesMissingRecordAndNonStringFieldsWithoutThrowing()
    {
        using var doc = JsonDocument.Parse("""
            {
              "composers": [
                { "composer": 123, "input": { "recordImport": { "entries": [{ "path": "ignored.md", "refusedChanges": 1 }] } } },
                {
                  "composer": "RecordImport",
                  "input": {
                    "recordImport": {
                      "entries": [
                        { "path": "no-record.md", "refusedChanges": 2 },
                        { "path": "non-string-record.md", "record": 42, "status": "created", "refusedChanges": 1 },
                        { "path": "null-record.md", "record": null, "status": "created", "refusedChanges": 3 },
                        { "path": "updated.md", "record": "id", "status": "updated", "refusedChanges": 1 },
                        { "path": "non-string-status.md", "status": 7, "refusedChanges": 1 },
                        { "path": 99, "refusedChanges": 1 },
                        { "path": "", "refusedChanges": 1 },
                        { "path": "zero.md", "refusedChanges": 0 }
                      ]
                    }
                  }
                }
              ]
            }
            """);

        var rows = ProposalRecordRow.IncompleteNew(doc.RootElement);

        Assert.Equal(
            [
                new RecordImportIncompleteRecord("no-record.md", null, 2),
                new RecordImportIncompleteRecord("non-string-record.md", null, 1),
                new RecordImportIncompleteRecord("null-record.md", null, 3),
            ],
            rows);
    }

    private static JsonNode ReadGolden(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(
        RepoPaths.FindRepoRoot(), "tests", "SIL.Motif.Tests.Contract", "Golden", "RecordImport", name + ".json")))!;

    private static JsonSchema CreateValidator()
    {
        using var stream = typeof(RecordImportResponse).Assembly.GetManifestResourceStream("SIL.Motif.Contract.Schemas.record-import.schema.json")!;
        var schema = JsonNode.Parse(stream)!;
        schema["$id"] = "https://example.invalid/motif/record-import.schema.json";
        return JsonSchema.FromText(schema.ToJsonString());
    }
}
