using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// End-to-end CLI tests for <c>compose-batch --template</c> with <c>--for-each</c> (IDs file or subject query),
/// <c>--rows</c> JSONL, and <c>--dry-run</c>.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComposeBatchForEachTemplateCliTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-batch-template-");
    private readonly string _project;
    private readonly string _firstEntry;
    private readonly string _secondEntry;
    private readonly string _firstForm;

    public ComposeBatchForEachTemplateCliTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        using var scratch = pristine.NewScratch();
        _project = scratch.ProjectId.Path;
        _firstEntry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
        _secondEntry = CanonicalId.FromGuid(pristine.Seed.SecondEntryId).Value;
        _firstForm = CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId).Value;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private CliProcessResult Run(params string[] arguments) =>
        CliInProcess.Run(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, true, arguments);

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void DryRunFromIdsFileStagesNothingAndPrintsExpandedIntentsInTextAndJson()
    {
        Assert.Equal(0, Run("new", "--project", _project, "--draft", "del-dry").ExitCode);
        var ids = WriteFile("ids.txt", $"# entries to remove\n\n{_firstEntry}\n{_secondEntry}\n");
        var template = WriteFile("delete.json", """
            {"verb":"compose-delete-lexical-entry","intent":{"entry":"{row.id}"}}
            """);

        var text = Run("compose-batch", "--draft", "del-dry", "--project", _project,
            "--for-each", "@" + ids, "--template", template, "--dry-run");
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("2 intent(s) from 2 row(s)", text.Output, StringComparison.Ordinal);
        Assert.Contains("nothing was staged", text.Output, StringComparison.Ordinal);
        Assert.Contains(_firstEntry, text.Output, StringComparison.Ordinal);
        Assert.Contains(_secondEntry, text.Output, StringComparison.Ordinal);

        var json = Run("compose-batch", "--draft", "del-dry", "--project", _project,
            "--for-each", "@" + ids, "--template", template, "--dry-run", "--json");
        Assert.Equal(0, json.ExitCode);
        var payload = JsonNode.Parse(json.Output)!.AsObject();
        Assert.True(payload["dryRun"]!.GetValue<bool>());
        Assert.Equal(2, payload["rowCount"]!.GetValue<int>());
        Assert.Equal(2, payload["intentCount"]!.GetValue<int>());
        Assert.Equal([_firstEntry, _secondEntry],
            payload["intents"]!.AsArray().Select(item => item!["intent"]!["entry"]!.GetValue<string>()));

        var shown = Run("show", "del-dry", "--project", _project, "--json");
        Assert.Equal(0, shown.ExitCode);
        var operations = JsonNode.Parse(shown.Output)!["operations"]!.AsArray();
        Assert.Empty(operations);
    }

    [Fact]
    public void DeleteTemplateFromIdsFileAndFromSubjectQueryBothStageDeleteOperations()
    {
        Assert.Equal(0, Run("new", "--project", _project, "--draft", "del-ids").ExitCode);
        var ids = WriteFile("del-ids.txt", $"# retire one entry\n{_firstEntry}\n");
        var template = WriteFile("del.json", """
            {"verb":"compose-delete-lexical-entry","intent":{"entry":"{row.id}"}}
            """);

        var fromIds = Run("compose-batch", "--draft", "del-ids", "--project", _project,
            "--for-each", "@" + ids, "--template", template, "--json");
        Assert.Equal(0, fromIds.ExitCode);
        var idsResult = JsonNode.Parse(fromIds.Output)!.AsObject();
        Assert.Equal(1, idsResult["intents"]!.AsArray().Count);

        Assert.Equal(0, Run("new", "--project", _project, "--draft", "del-query").ExitCode);
        var fromQuery = Run("compose-batch", "--draft", "del-query", "--project", _project,
            "--for-each", $"query entries --at 'file:{_project}' --where \"headword is {SeededProject.SecondForm}\"",
            "--template", template, "--json");
        Assert.True(fromQuery.ExitCode == 0, fromQuery.Output + fromQuery.Error);
        var queryResult = JsonNode.Parse(fromQuery.Output)!.AsObject();
        Assert.Equal(1, queryResult["intents"]!.AsArray().Count);
        Assert.Equal("compose-delete-lexical-entry",
            queryResult["intents"]![0]!["verb"]!.GetValue<string>());
    }

    [Fact]
    public void RowsJsonlExpandsEditAllomorphConditionTemplateWithTypedArrays()
    {
        Assert.Equal(0, Run("new", "--project", _project, "--draft", "edit-cond").ExitCode);
        var rows = WriteFile("edits.jsonl", JsonSerializer.Serialize(new
        {
            target = _firstForm,
            field = "phoneEnv",
            expectedEnvironments = Array.Empty<string>(),
            environments = Array.Empty<string>(),
        }) + "\n");
        var template = WriteFile("edit-cond.json", """
            {
              "verb": "compose-edit-allomorph-condition",
              "intent": {
                "target": "{row.target}",
                "field": "{row.field}",
                "expectedEnvironments": "{row.expectedEnvironments}",
                "environments": "{row.environments}"
              }
            }
            """);

        var result = Run("compose-batch", "--draft", "edit-cond", "--project", _project,
            "--rows", rows, "--template", template, "--dry-run", "--json");
        Assert.Equal(0, result.ExitCode);
        var intent = JsonNode.Parse(result.Output)!["intents"]![0]!["intent"]!.AsObject();
        Assert.Equal(_firstForm, intent["target"]!.GetValue<string>());
        Assert.Equal("phoneEnv", intent["field"]!.GetValue<string>());
        Assert.IsType<JsonArray>(intent["expectedEnvironments"]);
        Assert.IsType<JsonArray>(intent["environments"]);
    }

    [Fact]
    public void MissingRowFieldRefusesWholeBatchAndStagesNothing()
    {
        Assert.Equal(0, Run("new", "--project", _project, "--draft", "missing-field").ExitCode);
        var rows = WriteFile("missing.jsonl",
            JsonSerializer.Serialize(new { id = _firstEntry }) + "\n" +
            JsonSerializer.Serialize(new { other = _secondEntry }) + "\n");
        var template = WriteFile("del-missing.json", """
            {"verb":"compose-delete-lexical-entry","intent":{"entry":"{row.id}"}}
            """);

        var refused = Run("compose-batch", "--draft", "missing-field", "--project", _project,
            "--rows", rows, "--template", template, "--json");
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains(RefusalCodes.DraftForEachMissingField, refused.Output + refused.Error, StringComparison.Ordinal);
        Assert.Contains("Row 1", refused.Output + refused.Error, StringComparison.Ordinal);
        Assert.Contains("row.id", refused.Output + refused.Error, StringComparison.Ordinal);

        var shown = Run("show", "missing-field", "--project", _project, "--json");
        Assert.Equal(0, shown.ExitCode);
        Assert.Empty(JsonNode.Parse(shown.Output)!["operations"]!.AsArray());
    }

    [Fact]
    public void AgentCannotReadTemplateRowsOrIdsFileOutsideAllowedRoots()
    {
        const string canary = "SECRET_BATCH_TEMPLATE_CANARY_9E4B";
        var outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "motif-batch-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var ids = Path.Combine(outside, "ids.txt");
            var template = Path.Combine(outside, "template.json");
            File.WriteAllText(ids, canary + "\n");
            File.WriteAllText(template, "{\"verb\":\"compose-delete-lexical-entry\",\"intent\":{\"entry\":\"{row.id}\"}}");

            var projectDir = Path.GetDirectoryName(_project)!;
            var localTemplate = Path.Combine(projectDir, "local-t.json");
            var localRows = Path.Combine(projectDir, "local-r.jsonl");
            File.WriteAllText(localTemplate, "{\"verb\":\"compose-delete-lexical-entry\",\"intent\":{\"entry\":\"{row.id}\"}}");
            File.WriteAllText(localRows, "{\"id\":\"x\"}\n");

            var refusedIds = Run("compose-batch", "--draft", "d1", "--project", _project,
                "--for-each", "@" + ids, "--template", localTemplate,
                "--dry-run", "--autonomous", "--json");
            Assert.NotEqual(0, refusedIds.ExitCode);
            Assert.Contains(RefusalCodes.ReadInputOutsideAllowedRoots, refusedIds.Output + refusedIds.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(canary, refusedIds.Output + refusedIds.Error, StringComparison.Ordinal);

            var refusedTemplate = Run("compose-batch", "--draft", "d1", "--project", _project,
                "--rows", localRows, "--template", template,
                "--dry-run", "--autonomous", "--json");
            Assert.NotEqual(0, refusedTemplate.ExitCode);
            Assert.Contains(RefusalCodes.ReadInputOutsideAllowedRoots, refusedTemplate.Output + refusedTemplate.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void LiteralTargetPlaceholderSucceedsInBothDryRunAndLiveStaging()
    {
        Assert.Equal(0, Run("new", "--project", _project, "--draft", "literal-target").ExitCode);
        var rows = WriteFile("literal-target.jsonl",
            JsonSerializer.Serialize(new { name = "ph-a", repr = "zz1" }) + "\n");
        var template = WriteFile("literal-target.json", """
            {"verb":"compose-author-phoneme","intent":{"name":"{row.name} {target}","representations":["{row.repr}"]}}
            """);

        var dryRun = Run("compose-batch", "--draft", "literal-target", "--project", _project,
            "--rows", rows, "--template", template, "--dry-run", "--json");
        Assert.True(dryRun.ExitCode == 0, dryRun.Output + dryRun.Error);
        Assert.Equal("ph-a {target}",
            JsonNode.Parse(dryRun.Output)!["intents"]![0]!["intent"]!["name"]!.GetValue<string>());

        var staged = Run("compose-batch", "--draft", "literal-target", "--project", _project,
            "--rows", rows, "--template", template, "--json");
        Assert.True(staged.ExitCode == 0, staged.Output + staged.Error);
        Assert.Equal(1, JsonNode.Parse(staged.Output)!["intents"]!.AsArray().Count);
    }

    [Fact]
    public void FlattenQueryFlagsPreservesRepeatableTwinValues()
    {
        var syntax = CommandCatalog.All.Single(command => command.Name == "query subject").Cli!.Syntax;
        Assert.NotNull(syntax);
        var parsed = CliOptionParser.Parse(syntax,
            ["words", "--in", "texts", "--twin", "A", "--twin", "B"],
            enforceRequired: false, enforceGroups: false);
        Assert.True(parsed.Ok, parsed.Error);

        var flags = ComposeBatchTemplateCli.FlattenQueryFlags(parsed);
        Assert.Equal("A\nB", flags["twin"]);
        Assert.True(SubjectQueryCli.TryBuildRequest("words", _project, null, flags, null, out var request));
        Assert.Equal(["A", "B"], request!.Twin);
    }
}
