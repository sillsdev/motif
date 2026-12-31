using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>Follows each paged tool's answer to the last page and compares the rows with one whole call.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class PageCursorFollowToolTests(PristineProjectFixture pristine)
{
    // Paged tools this class does not follow: their rows need a store, Trial or import this seed does not build.
    private static readonly string[] NotFollowed =
    [
        "motif_activity", "motif_check_grammar", "motif_decision_evidence", "motif_disposition_list",
        "motif_evidence_export", "motif_explain", "motif_findings", "motif_grammar_duplication",
        "motif_grammar_progress", "motif_guide_check", "motif_guide_show", "motif_guide_source_list",
        "motif_import_lexicon_document", "motif_import_record", "motif_issue_list", "motif_job", "motif_jobs_list",
        "motif_list_requests", "motif_parsimony_expectations", "motif_parsimony_measures",
        "motif_phonology_examples_list", "motif_phonology_examples_show", "motif_progress", "motif_source_passage",
        "motif_sources", "motif_texts",
    ];

    private static readonly string[] Words = ["motifa", "motifb", "motifc", "motifd", "motife"];

    private static (string Tool, (string Name, object Value)[] Arguments, string Rows, int Limit)[] Samples() =>
    [
        ("motif_assess", [("words", Words)], "words", 2),
        ("motif_query", [("from", "entries")], "rows", 2),
        ("motif_query", [("from", "objects")], "rows", 100),
        ("motif_proposals", [], "proposals", 1),
        ("motif_proposals", [("proposal", "paged")], "operations", 2),
    ];

    [Fact]
    public void EveryPagedToolIsFollowedOrNamedAsNotFollowed()
    {
        var paged = MotifMcpServer.Expose(ToolProfile.Load("full"))
            .Where(tool => tool.Tool.ArgumentNames.Contains("cursor")).Select(tool => tool.Name).ToArray();
        var followed = Samples().Select(sample => sample.Tool).Distinct().ToArray();

        Assert.Empty(followed.Intersect(NotFollowed));
        var missing = paged.Except(followed).Except(NotFollowed).Order(StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0, "MISSING " + string.Join(" | ", missing));
    }

    [Fact]
    public async Task FollowingTheAnswerToTheLastPageGivesTheRowsOfOneCall()
    {
        using var project = new WalkthroughProject(pristine, configure: (cache, _, _) => SeededGdrs.Seed(cache));
        var context = Prepare(project);
        for (var i = 0; i < 3; i++)
            await CallAsync(context, "motif_start_proposal", ("draft", i == 0 ? "paged" : "other" + i),
                ("label", "A paged draft"), ("rationale", "Pages."));
        await CallAsync(context, "motif_compose_batch", ("draft", "paged"), ("intents", Enumerable.Range(0, 3).Select(i =>
            new { verb = "compose-author-phoneme", intent = new { name = "Pg" + i, representations = new[] { "pg" + i } } })
            .ToArray()));

        var problems = new List<string>();
        foreach (var (tool, arguments, rows, limit) in Samples())
        {
            try { await FollowAsync(context, tool, arguments, rows, limit); }
            catch (Exception failure)
            {
                problems.Add($"{tool} {string.Join(' ', arguments.Select(a => a.Name))} {rows}: {failure.Message}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n\n", problems));
    }

    [Fact]
    public async Task AWordsCallIsAlsoPagedByRepeatingItWithItsCursor()
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        var first = (await CallAsync(context, "motif_assess", ("words", Words), ("limit", 2))).GetProperty("result");

        var second = (await CallAsync(context, "motif_assess", ("words", Words), ("limit", 2), ("cursor", Next(first)!)))
            .GetProperty("result");

        Assert.Equal(2, second.GetProperty("offset").GetInt32());
    }

    [Fact]
    public async Task ARunCutByMaxWordsIsPagedByRepeatingTheCall()
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(project.FwDataPath, "evaluation",
            [project.TextId], [], new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null)));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await CallAsync(context, "motif_assess", [("max_words", "1"), ("limit", 1),
                .. cursor is null ? Array.Empty<(string, object)>() : [("cursor", cursor)]]);
            var result = page.GetProperty("result");
            Assert.False(result.TryGetProperty("assessment", out var saidId) && saidId.ValueKind == JsonValueKind.String, page.ToString());
            seen.AddRange(result.GetProperty("words").EnumerateArray().Select(word => word.GetProperty("word").GetString()!));
            cursor = Next(result);
            if (cursor is not null)
                Assert.Contains("repeat this call", page.GetProperty("next").GetString(), StringComparison.Ordinal);
            Assert.True(seen.Count <= 500, "the cursor does not reach the end");
        }
        while (cursor is not null);

        var whole = (await CallAsync(context, "motif_assess", ("max_words", "1"), ("limit", 200))).GetProperty("result");
        Assert.True(seen.Count > 1, "the cut run has one page only");
        Assert.Equal(whole.GetProperty("words").EnumerateArray().Select(word => word.GetProperty("word").GetString()!), seen);
    }

    [Fact]
    public async Task NullsWrittenDefaultsAndTheSameProjectWrittenAnotherWayKeepTheCursor()
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        var first = (await CallAsync(context, "motif_query", ("from", "entries"), ("limit", 1))).GetProperty("result");
        var cursor = Next(first)!;

        await CallAsync(context, "motif_query", ("from", "entries"), ("limit", 1), ("cursor", cursor),
            ("where", null!), ("group", null!), ("fold_case", false),
            ("project", Path.GetRelativePath(Environment.CurrentDirectory, context.ProjectPath)));
    }

    [Fact]
    public async Task AWhereThatIsNotJsonGetsTheToolsOwnError()
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        var arguments = new Dictionary<string, JsonElement>
        {
            ["project"] = JsonSerializer.SerializeToElement(context.ProjectPath),
            ["from"] = JsonSerializer.SerializeToElement("entries"),
            ["where"] = JsonSerializer.SerializeToElement("[x"),
            ["cursor"] = JsonSerializer.SerializeToElement(SIL.Motif.Contract.Responses.ResultPaging.Cursor(5)),
        };

        async Task<string> Query() => (await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
            "motif_query", arguments, CancellationToken.None)).StructuredContent?.ToString() ?? string.Empty;

        var with = await Query();
        arguments.Remove("cursor");

        Assert.DoesNotContain("tool.failed", with, StringComparison.Ordinal);
        Assert.Equal(await Query(), with);
    }

    [Fact]
    public async Task AWordsFileEditedDuringTheParseDoesNotTieTheCursorToTheNewList()
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        var file = Path.Combine(Path.GetDirectoryName(project.FwDataPath)!, "words.txt");
        File.WriteAllLines(file, Words);
        JsonElement first;
        using (TestPoints.AssessParsed.Set(() => File.WriteAllLines(file, Words.Reverse())))
            first = (await CallAsync(context, "motif_assess", ("words_file", file), ("limit", 2))).GetProperty("result");

        var answer = await RefusedAsync(context, "motif_assess", ("words_file", file), ("limit", 2),
            ("cursor", Next(first)!));

        Assert.Contains("paging.invalid", answer, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ABlankWordsFileDoesNotLetAnotherWordsCursorThrough(string blank)
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        var first = (await CallAsync(context, "motif_assess", ("words", Words), ("limit", 1))).GetProperty("result");

        var answer = await RefusedAsync(context, "motif_assess", ("words", Words[2..]), ("words_file", blank), ("limit", 1),
            ("cursor", Next(first)!));

        Assert.Contains("paging.invalid", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APaddedWordsFilePathDoesNotLetAnotherWordsCursorThrough()
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        var file = Path.Combine(Path.GetDirectoryName(project.FwDataPath)!, "words.txt");
        File.WriteAllLines(file, Words[2..]);
        var first = (await CallAsync(context, "motif_assess", ("words", Words), ("limit", 1))).GetProperty("result");

        var answer = await RefusedAsync(context, "motif_assess", ("words_file", " " + file + " "), ("limit", 1),
            ("cursor", " " + Next(first)! + " "));

        Assert.Contains("paging.invalid", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWordsFileTheToolMayNotReadIsRefusedByTheReadGuardEvenWithAnotherQuerysCursor()
    {
        using var project = new WalkthroughProject(pristine);
        var context = Prepare(project);
        // Beside the project's folder, so outside every root an agent may read.
        var outside = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(project.FwDataPath))!,
            Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllLines(outside, Words[2..]);

        var without = await RefusedAsync(context, "motif_assess", ("words_file", outside));
        var with = await RefusedAsync(context, "motif_assess", ("words_file", outside),
            ("cursor", SIL.Motif.Contract.Responses.ResultPaging.Cursor(5)));

        Assert.DoesNotContain("paging.invalid", with, StringComparison.Ordinal);
        Assert.Equal(without, with);
        File.Delete(outside);
    }

    private static async Task<string> RefusedAsync(ServerContext context, string tool,
        params (string Name, object Value)[] values)
    {
        var arguments = new Dictionary<string, JsonElement>
            { ["project"] = JsonSerializer.SerializeToElement(context.ProjectPath) };
        foreach (var (name, value) in values) arguments[name] = JsonSerializer.SerializeToElement(value);
        var response = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")), tool,
            arguments, CancellationToken.None);
        Assert.True(response.IsError, $"MCP {tool} returned {response.StructuredContent?.ToString()}");
        return response.StructuredContent!.Value.GetRawText();
    }

    private static async Task FollowAsync(ServerContext context, string tool, (string Name, object Value)[] arguments,
        string rows, int limit)
    {
        var whole = Rows((await CallAsync(context, tool, [.. arguments, ("limit", 200)])).GetProperty("result"), rows);
        Assert.True(whole.Count > 1, "the seed gives one page only");
        var page = await CallAsync(context, tool, [.. arguments, ("limit", Math.Min(limit, Math.Max(1, whole.Count - 1)))]);
        var seen = new List<string>();
        for (var count = 0; ; count++)
        {
            Assert.True(count <= whole.Count, "the cursor does not reach the end");
            var result = page.GetProperty("result");
            seen.AddRange(Rows(result, rows));
            if (Next(result) is not { } cursor) break;
            // An answer that names a stored Assessment is followed by that name, as its next text says.
            var next = page.TryGetProperty("next", out var said) ? said.GetString() ?? string.Empty : string.Empty;
            var again = next.Contains("assessment=", StringComparison.Ordinal)
                ? [("assessment", result.GetProperty("assessment").GetString()!)]
                : arguments;
            page = await CallAsync(context, tool, [.. again, ("limit", limit), ("cursor", cursor)]);
        }
        Assert.Equal(whole, seen);
    }

    private static string? Next(JsonElement result)
    {
        if (result.TryGetProperty("nextCursor", out var cursor) && cursor.ValueKind == JsonValueKind.String)
            return cursor.GetString();
        return result.TryGetProperty("truncated", out var cut) && cut.ValueKind == JsonValueKind.Object ? Next(cut) : null;
    }

    private static List<string> Rows(JsonElement result, string rows) =>
        // A Proposal row says how long ago it changed, so its id stands for it.
        result.GetProperty(rows).EnumerateArray()
            .Select(row => row.ValueKind == JsonValueKind.Object && row.TryGetProperty("proposalId", out var id)
                ? id.GetRawText() : row.GetRawText())
            .ToList();

    private static ServerContext Prepare(WalkthroughProject project)
    {
        var path = project.FwDataPath;
        var opened = ProposalCommands.Open(new OpenRequest(path, "1.0"));
        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, Path.GetFileNameWithoutExtension(path));
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RunnerOptions.ResolveRoot());
        Assert.True(capture.Succeeded, capture.Refusal?.Message);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(project.ManagedRoot, "follow-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
            { words = Words.Select(word => new { word, outcome = "complete" }).ToArray() });
        return new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), parser)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null, parserPath: parser);
    }

    private static async Task<JsonElement> CallAsync(ServerContext context, string tool,
        params (string Name, object Value)[] values)
    {
        var arguments = new Dictionary<string, JsonElement>
            { ["project"] = JsonSerializer.SerializeToElement(context.ProjectPath) };
        if (tool == "motif_compose_batch") arguments["guide"] = JsonSerializer.SerializeToElement("GDR-1");
        foreach (var (name, value) in values) arguments[name] = JsonSerializer.SerializeToElement(value);
        var response = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")), tool,
            arguments, CancellationToken.None);
        Assert.True(response.IsError != true, $"MCP {tool} returned {response.StructuredContent?.ToString()}");
        return response.StructuredContent!.Value;
    }
}
