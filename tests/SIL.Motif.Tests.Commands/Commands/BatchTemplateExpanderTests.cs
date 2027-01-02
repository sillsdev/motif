using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Unit tests for <see cref="BatchTemplateExpander"/> template expansion over IDs, JSONL rows, and query tokens.</summary>
public sealed class BatchTemplateExpanderTests
{
    [Fact]
    public void ReadIdsRowsSkipsBlankAndCommentLinesAndTrimsEntries()
    {
        var outcome = BatchTemplateExpander.ReadIdsRows("# header comment\n\n  --id-1  \r\n   # indented comment\n--id-2\n\n");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["--id-1", "--id-2"], outcome.Value!.Select(row => row["id"]!.GetValue<string>()));
    }

    [Fact]
    public void ReadIdsRowsRefusesWhenOnlyCommentsOrBlanksRemain()
    {
        var outcome = BatchTemplateExpander.ReadIdsRows("# only comments\n  \n# none\n");

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.DraftForEachEmpty, outcome.Refusal!.Code);
    }

    [Fact]
    public void ReadJsonlRowsParsesObjectsAndSkipsBlankLines()
    {
        var outcome = BatchTemplateExpander.ReadJsonlRows("""
            {"id":"e1","headword":"cat"}

            {"id":"e2","headword":"dog","tags":["a","b"]}
            """);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, outcome.Value!.Count);
        Assert.Equal("dog", outcome.Value[1]["headword"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("not json", "line 1")]
    [InlineData("{\"id\":\"e1\"}\n[1,2,3]", "line 2")]
    [InlineData("{\"id\":\"e1\"}\n\"just-a-string\"", "line 2")]
    public void ReadJsonlRowsRefusesInvalidOrNonObjectLinesWithLineNumber(string content, string expectedLine)
    {
        var outcome = BatchTemplateExpander.ReadJsonlRows(content);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.DraftInvalid, outcome.Refusal!.Code);
        Assert.Contains(expectedLine, outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadTemplateIntentsAcceptsSingleObjectOrArray()
    {
        var single = BatchTemplateExpander.ReadTemplateIntents("""
            {"verb":"compose-delete-lexical-entry","intent":{"entry":"{row.id}"}}
            """);
        var array = BatchTemplateExpander.ReadTemplateIntents("""
            [
              {"verb":"compose-delete-lexical-entry","intent":{"entry":"{row.id}"}},
              {"verb":"compose-author-phoneme","intent":{"name":"{row.name}","representations":["a"]}}
            ]
            """);

        Assert.True(single.Succeeded, single.Refusal?.Message);
        Assert.Single(single.Value!);
        Assert.True(array.Succeeded, array.Refusal?.Message);
        Assert.Equal(2, array.Value!.Count);
    }

    [Theory]
    [InlineData("{bad")]
    [InlineData("[]")]
    [InlineData("[\"not-an-object\"]")]
    [InlineData("{\"verb\":\"compose-delete-lexical-entry\"}")]
    [InlineData("{\"intent\":{}}")]
    public void ReadTemplateIntentsRefusesInvalidTemplates(string json)
    {
        var outcome = BatchTemplateExpander.ReadTemplateIntents(json);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.DraftInvalid, outcome.Refusal!.Code);
    }

    [Fact]
    public void ExpandPreservesJsonTypesForFullStringPlaceholdersAndSupportsNestedPaths()
    {
        var rows = new List<JsonObject>
        {
            JsonNode.Parse("""
                {
                  "id": "r1",
                  "kind": "mode-a",
                  "emptyList": [],
                  "refs": ["ref-1", "ref-2"],
                  "count": 3,
                  "flag": true,
                  "nullable": null,
                  "meta": {"nested": {"label": "alpha"}},
                  "items": [{"name": "beta"}],
                  "kebab-key": "gamma",
                  "tagged@syn": "delta"
                }
                """)!.AsObject(),
        };
        var templates = BatchTemplateExpander.ReadTemplateIntents("""
            {
              "verb": "compose-synthetic",
              "intent": {
                "id": "{row.id}",
                "kind": "{row.kind}",
                "emptyList": "{row.emptyList}",
                "refs": "{row.refs}",
                "count": "{row.count}",
                "flag": "{row.flag}",
                "nullable": "{row.nullable}",
                "note": "{row.meta.nested.label}: {row.items.0.name} ({row.kebab-key}/{row.tagged@syn})"
              }
            }
            """).Value!;

        var expanded = BatchTemplateExpander.Expand(rows, templates);

        Assert.True(expanded.Succeeded, expanded.Refusal?.Message);
        Assert.Equal(1, expanded.Value!.RowCount);
        Assert.Equal(1, expanded.Value.IntentCount);
        var intent = expanded.Value.Intents[0]["intent"]!.AsObject();
        Assert.IsType<JsonArray>(intent["emptyList"]);
        Assert.Equal(["ref-1", "ref-2"], intent["refs"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(3, intent["count"]!.GetValue<int>());
        Assert.True(intent["flag"]!.GetValue<bool>());
        Assert.True(intent.ContainsKey("nullable"));
        Assert.Null(intent["nullable"]);
        Assert.Equal("alpha: beta (gamma/delta)", intent["note"]!.GetValue<string>());
    }

    [Fact]
    public void ExpandInterpolatesInOnePassAndLeavesUnrelatedBracesUntouched()
    {
        var rows = new List<JsonObject>
        {
            JsonNode.Parse("""{"id":"{row.secret}","secret":"SHOULD_NOT_EXPAND"}""")!.AsObject(),
        };
        var templates = BatchTemplateExpander.ReadTemplateIntents("""
            {"verb":"compose-author-phoneme","intent":{"name":"{row.id} {target} {2,3}","representations":["a"]}}
            """).Value!;

        var expanded = BatchTemplateExpander.Expand(rows, templates);

        Assert.True(expanded.Succeeded, expanded.Refusal?.Message);
        Assert.Equal("{row.secret} {target} {2,3}", expanded.Value!.Intents[0]["intent"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void ExpandMissingFieldOnAnyRowRefusesWholeBatchNamingRowIndexAndField()
    {
        var rows = new List<JsonObject>
        {
            JsonNode.Parse("""{"id":"e1","headword":"alpha"}""")!.AsObject(),
            JsonNode.Parse("""{"id":"e2","headword":"beta"}""")!.AsObject(),
            JsonNode.Parse("""{"id":"e3"}""")!.AsObject(),
        };
        var templates = BatchTemplateExpander.ReadTemplateIntents("""
            {"verb":"compose-delete-lexical-entry","intent":{"entry":"{row.id}","note":"drop {row.headword}"}}
            """).Value!;

        var expanded = BatchTemplateExpander.Expand(rows, templates);

        Assert.False(expanded.Succeeded);
        Assert.Equal(RefusalCodes.DraftForEachMissingField, expanded.Refusal!.Code);
        Assert.Equal("2", expanded.Refusal.Facts["rowIndex"]);
        Assert.Equal("row.headword", expanded.Refusal.Facts["field"]);
        Assert.Equal("1", expanded.Refusal.Facts["problemCount"]);
        Assert.Contains("Row 2", expanded.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("row.headword", expanded.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was staged", expanded.Refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{row}")]
    [InlineData("{row.}")]
    [InlineData("{row.a..b}")]
    public void ExpandRefusesMalformedRowPlaceholders(string token)
    {
        var rows = BatchTemplateExpander.ReadIdsRows("e1\n").Value!;
        var templates = BatchTemplateExpander.ReadTemplateIntents($$$"""
            {"verb":"compose-delete-lexical-entry","intent":{"entry":"{{{token}}}"}}
            """).Value!;

        var expanded = BatchTemplateExpander.Expand(rows, templates);

        Assert.False(expanded.Succeeded);
        Assert.Equal(RefusalCodes.DraftForEachUnknownPlaceholder, expanded.Refusal!.Code);
        Assert.Contains(token, expanded.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpandExpandsMultipleTemplatesPerRowInRowMajorOrder()
    {
        var rows = BatchTemplateExpander.ReadIdsRows("e1\ne2\n").Value!;
        var templates = BatchTemplateExpander.ReadTemplateIntents("""
            [
              {"verb":"compose-author-phoneme","intent":{"name":"a-{row.id}","representations":["a"]}},
              {"verb":"compose-author-phoneme","intent":{"name":"b-{row.id}","representations":["b"]}}
            ]
            """).Value!;

        var expanded = BatchTemplateExpander.Expand(rows, templates);

        Assert.True(expanded.Succeeded, expanded.Refusal?.Message);
        Assert.Equal(2, expanded.Value!.RowCount);
        Assert.Equal(4, expanded.Value.IntentCount);
        Assert.Equal(["a-e1", "b-e1", "a-e2", "b-e2"],
            expanded.Value.Intents.Select(item => item["intent"]!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void SplitArgumentsHandlesQuotesEscapesAndUnclosedQuotes()
    {
        var ok = BatchTemplateExpander.SplitArguments("query entries --where \"pos is 'Noun'\" --select id,headword");
        Assert.True(ok.Succeeded, ok.Refusal?.Message);
        Assert.Equal(["query", "entries", "--where", "pos is 'Noun'", "--select", "id,headword"], ok.Value!);

        var unclosed = BatchTemplateExpander.SplitArguments("query entries --where \"pos is Noun");
        Assert.False(unclosed.Succeeded);
        Assert.Equal(RefusalCodes.DraftInvalid, unclosed.Refusal!.Code);
    }

    [Fact]
    public void SplitArgumentsPreservesWindowsPathsAndHandlesEscapes()
    {
        var unquoted = BatchTemplateExpander.SplitArguments(
            @"query entries --at C:\Users\alice\new\test\proj.fwdata");
        Assert.True(unquoted.Succeeded, unquoted.Refusal?.Message);
        Assert.Equal(["query", "entries", "--at", @"C:\Users\alice\new\test\proj.fwdata"], unquoted.Value!);

        var doubleQuoted = BatchTemplateExpander.SplitArguments(
            "query entries --at \"file:C:\\new\\test\\proj.fwdata\" --where \"pos is \\\"Noun\\\"\"");
        Assert.True(doubleQuoted.Succeeded, doubleQuoted.Refusal?.Message);
        Assert.Equal(
            ["query", "entries", "--at", @"file:C:\new\test\proj.fwdata", "--where", "pos is \"Noun\""],
            doubleQuoted.Value!);

        var unc = BatchTemplateExpander.SplitArguments(
            "query entries --select \"\\\\server\\share\\proj.fwdata\" --at \\\\server\\share\\dir\\");
        Assert.True(unc.Succeeded, unc.Refusal?.Message);
        Assert.Equal(
            ["query", "entries", "--select", @"\\server\share\proj.fwdata", "--at", @"\\server\share\dir\"],
            unc.Value!);

        var trailingQuoted = BatchTemplateExpander.SplitArguments("query entries --at \"C:\\dir\\\\\"");
        Assert.True(trailingQuoted.Succeeded, trailingQuoted.Refusal?.Message);
        Assert.Equal(["query", "entries", "--at", @"C:\dir\"], trailingQuoted.Value!);

        var escapedSpace = BatchTemplateExpander.SplitArguments(@"query entries --where pos\ is\ Noun");
        Assert.True(escapedSpace.Succeeded, escapedSpace.Refusal?.Message);
        Assert.Equal(["query", "entries", "--where", "pos is Noun"], escapedSpace.Value!);
    }
}
