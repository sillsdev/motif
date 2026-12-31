using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Follows each paged command's own hint, as printed, to the last page and compares the rows with one whole call.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class PageCursorFollowCliTests : IDisposable
{
    // Paged commands this class does not follow: their rows need a store, Trial or import this seed does not build.
    private static readonly string[] NotFollowed =
    [
        "activity", "assess", "disposition list", "evidence export", "evidence list", "evidence show", "explain",
        "grammar check", "grammar duplication", "grammar progress", "guide check", "guide list", "guide show",
        "guide source list", "import", "import lexicon-document", "issue list", "jobs list", "jobs show", "log",
        "parsimony expectations", "phonology-examples list", "phonology-examples results",
        "phonology-examples show", "progress", "source list", "source passage", "source show", "source where",
        "texts list", "warnings",
    ];

    private readonly string _root = MachineScope.UniqueScratch("motif-follow-cursor-");
    private readonly PristineProjectFixture _pristine;

    public PageCursorFollowCliTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private CliProcessResult Run(params string[] arguments) =>
        CliInProcess.Run(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, true, arguments);

    private CliProcessResult Ok(params string[] arguments)
    {
        var run = Run(arguments);
        Assert.True(run.ExitCode == 0, string.Join(' ', arguments) + "\n" + run.Output + run.Error);
        return run;
    }

    private static (string Command, string[] Arguments, string Rows)[] Samples(string project) =>
    [
        ("query subject", ["query", "entries", "--project", project], "rows"),
        ("query subject", ["query", "senses", "--project", project], "rows"),
        ("query subject", ["query", "objects", "--project", project], "rows"),
        ("query forms", ["query", "forms", "--project", project, "--at", "baseline", "--where", "kind=lexeme", "--where", "morph-type=stem"], "result.rows"),
        ("show", ["show", "paged", "--project", project], "operations"),
        ("list requests", ["list", "requests", "--project", project], "requests"),
        ("proposals", ["proposals", "--project", project], "proposals"),
        ("parsimony measures", ["parsimony", "measures", "--project", project], "measures"),
    ];

    [Fact]
    public void EveryPagedCommandIsFollowedOrNamedAsNotFollowed()
    {
        var paged = CommandCatalog.CliCommands
            .Where(command => command.RequestType.GetProperty("Cursor") is not null ||
                command.Cli!.UsageLines.Any(line => line.Contains("--cursor", StringComparison.Ordinal)))
            .Select(command => command.Name).Distinct().ToArray();
        var followed = Samples("p").Select(sample => sample.Command).Distinct().ToArray();

        Assert.Empty(followed.Intersect(NotFollowed));
        var missing = paged.Except(followed).Except(NotFollowed).Order(StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0, "MISSING " + string.Join(" | ", missing));
    }

    [Fact]
    public void FollowingTheHintToTheLastPageGivesTheRowsOfOneCall()
    {
        using var project = new WalkthroughProject(_pristine);
        var path = project.FwDataPath;
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Path.Combine(_root, "machine"));
        Assert.True(capture.Succeeded, capture.Refusal?.Message);
        for (var i = 0; i < 3; i++)
        {
            Ok("request", "create", "--project", path, "--kind", "word", "--target", "w" + i, "--label", "l" + i);
            Ok("new", "--project", path, "--draft", i == 0 ? "paged" : "other" + i);
        }
        var intents = Path.Combine(_root, "intents.json");
        File.WriteAllText(intents, JsonSerializer.Serialize(new
        {
            intents = Enumerable.Range(0, 3).Select(i => new
                { verb = "compose-author-phoneme", intent = new { name = "p" + i, representations = new[] { "p" + i } } }),
        }));
        Ok("compose-batch", "--project", path, "--draft", "paged", "--intents", intents);

        var problems = new List<string>();
        foreach (var (_, arguments, rows) in Samples(path))
        {
            var label = string.Join(' ', arguments.Where(argument => argument != path));
            try { Follow(arguments, rows); }
            catch (Exception failure) { problems.Add($"{label}: {failure.Message}"); }
        }
        Assert.True(problems.Count == 0, string.Join("\n\n", problems));
    }

    [Fact]
    public void EveryRepeatedWhereIsPartOfTheQueryInAnyOrder()
    {
        using var project = new WalkthroughProject(_pristine);
        var path = project.FwDataPath;
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Path.Combine(_root, "machine"));
        Assert.True(capture.Succeeded, capture.Refusal?.Message);
        string[] Forms(params string[] selectors) =>
        [
            "query", "forms", "--project", path, "--at", "baseline", "--limit", "1", "--json",
            .. selectors.SelectMany(selector => new[] { "--where", selector }),
        ];
        var first = JsonNode.Parse(Ok(Forms("kind=lexeme", "morph-type=stem")).Output)!;
        var cursor = first["result"]!["truncated"]!["nextCursor"]!.GetValue<string>();

        Ok([.. Forms("morph-type=stem", "kind=lexeme"), "--cursor", cursor]);
        foreach (var other in new[] { Forms("form=zzz", "morph-type=stem"), Forms("morph-type=stem") })
        {
            var refused = Run([.. other, "--cursor", cursor]);
            Assert.Contains("paging.invalid", refused.Output + refused.Error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("list", "requests")]
    [InlineData("proposals", null)]
    public void AnUnresolvableProjectWithACursorIsReportedByTheCommand(string verb, string? noun)
    {
        string[] command = [verb, .. noun is null ? Array.Empty<string>() : [noun], "--project", "\0", "--json"];
        var plain = Run(command);
        var paged = Run([.. command, "--cursor", SIL.Motif.Contract.Responses.ResultPaging.Cursor(5)]);

        Assert.True(paged.ExitCode == 1, paged.Output + paged.Error);
        Assert.Contains("project.invalid", paged.Error + paged.Output, StringComparison.Ordinal);
        Assert.Equal(plain.ExitCode, paged.ExitCode);
    }

    [Fact]
    public void AnUnreadableQueryDocumentWithACursorIsReportedAsWithoutOne()
    {
        var document = Path.Combine(_root, "query.json");
        File.WriteAllText(document, "{}");
        using var locked = new FileStream(document, FileMode.Open, FileAccess.Read, FileShare.None);
        string[] command = ["query", "--project", Path.Combine(_root, "a.fwdata"), "--query-json", document, "--json"];

        var plain = Run(command);
        var paged = Run([.. command, "--cursor", SIL.Motif.Contract.Responses.ResultPaging.Cursor(5)]);

        Assert.True((plain.Output + plain.Error).Contains("cannot be read", StringComparison.Ordinal), plain.Output + plain.Error);
        Assert.Equal(plain.ExitCode, paged.ExitCode);
        Assert.Equal(plain.Output + plain.Error, paged.Output + paged.Error);
    }

    [Fact]
    public void ACursorFromOneQueryDocumentOnStandardInputIsRefusedForAnother()
    {
        using var project = new WalkthroughProject(_pristine);
        var path = project.FwDataPath;
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Path.Combine(_root, "machine"));
        Assert.True(capture.Succeeded, capture.Refusal?.Message);
        string Document(string morphType) => JsonSerializer.Serialize(new
        {
            version = "motif.query.v2", from = "forms", at = "baseline", limit = 1,
            where = new { field = "morph-type", op = "eq", value = morphType },
        });
        CliProcessResult Query(string document, params string[] more) => CliInProcess.RunStart(
            CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, true,
                ["query", "--project", path, "--query-json", "-", "--json", .. more]), document);
        var first = Query(Document("stem"));
        Assert.True(first.ExitCode == 0, first.Output + first.Error);
        var cursor = JsonNode.Parse(first.Output)!["result"]!["truncated"]!["nextCursor"]!.GetValue<string>();

        var same = Query(Document("stem"), "--cursor", cursor);
        var other = Query(Document("suffix"), "--cursor", cursor);

        Assert.True(same.ExitCode == 0, same.Output + same.Error);
        Assert.Contains("paging.invalid", other.Output + other.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AWhereThatIsNotJsonGetsTheCommandsOwnError()
    {
        string[] query = ["query", "forms", "--project", Path.Combine(_root, "a.fwdata"), "--where", "[zz", "--json"];

        var without = Run(query);
        var with = Run([.. query, "--cursor", SIL.Motif.Contract.Responses.ResultPaging.Cursor(5)]);

        Assert.DoesNotContain("cli.unexpected", with.Output + with.Error, StringComparison.Ordinal);
        Assert.Equal((without.ExitCode, without.Output), (with.ExitCode, with.Output));
    }

    [Fact]
    public void ALabelCalledFalseIsPartOfTheQuery()
    {
        using var project = new WalkthroughProject(_pristine);
        var path = project.FwDataPath;
        for (var i = 0; i < 3; i++) Ok("new", "--project", path, "--draft", "d" + i);
        var cursor = JsonNode.Parse(Ok("proposals", "--project", path, "--limit", "2", "--json").Output)!["nextCursor"]!.GetValue<string>();

        var other = Run("proposals", "--project", path, "--limit", "2", "--cursor", cursor, "--label", "false", "--json");

        Assert.Contains("paging.invalid", other.Output + other.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void EachBatchLinesCursorBelongsToThatLinesQuery()
    {
        using var project = new WalkthroughProject(_pristine);
        var path = project.FwDataPath;
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Path.Combine(_root, "machine"));
        Assert.True(capture.Succeeded, capture.Refusal?.Message);
        string Batch(params object[] lines) => string.Join('\n', lines.Select(line => JsonSerializer.Serialize(line)));
        JsonNode Answer(string batch)
        {
            var run = CliInProcess.RunStart(CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath,
                true, ["query", "entries", "--project", path, "--batch", "-"]), batch);
            Assert.True(run.ExitCode == 0, run.Output + run.Error);
            return JsonNode.Parse(run.Output.Split('\n')[0])!;
        }
        var first = Answer(Batch(new { limit = 1 }));
        var cursor = (first["result"]!["nextCursor"] ?? first["result"]!["truncated"]!["nextCursor"])!.GetValue<string>();

        var same = Answer(Batch(new { limit = 1, cursor }));
        var other = Answer(Batch(new { limit = 1, sort = "id", cursor }));

        Assert.NotNull(same["result"]);
        Assert.Contains("paging.invalid", other.ToJsonString(), StringComparison.Ordinal);
    }

    private void Follow(string[] arguments, string rows)
    {
        var whole = Rows(Ok([.. arguments, "--limit", "200", "--json"]), rows);
        var size = Math.Max(1, (whole.Count + 2) / 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(whole.Count > 1, "the seed gives one page only");
        var seen = new List<string>();
        string[] next = [.. arguments, "--limit", size];
        for (var page = 0; next.Length > 0; page++)
        {
            Assert.True(page <= whole.Count, "the hint does not reach the end");
            var json = Ok([.. next, "--json"]);
            seen.AddRange(Rows(json, rows));
            var cursor = JsonNode.Parse(json.Output)!["nextCursor"]?.GetValue<string>() ??
                JsonNode.Parse(json.Output)!["truncated"]?["nextCursor"]?.GetValue<string>() ??
                JsonNode.Parse(json.Output)!["result"]?["truncated"]?["nextCursor"]?.GetValue<string>();
            // These print no next step in their text, so the same command with the cursor is the way on.
            var unhinted = next[0] == "list";
            next = cursor is null ? [] : unhinted ? WithCursor(next, cursor) : Hinted(Ok(next).Output, next, cursor);
        }
        Assert.Equal(whole, seen);
    }

    private static List<string> Rows(CliProcessResult run, string rows) =>
        rows.Split('.').Aggregate(JsonNode.Parse(run.Output)!, (node, name) => node[name]!).AsArray().Select(row => row!.ToJsonString()).ToList();

    // The command the text answer prints; a bare "--cursor x" means the same command with it added.
    private static string[] Hinted(string text, string[] previous, string cursor)
    {
        // A JSON answer carries the command in its own field.
        if (text.TrimStart().StartsWith('{')) text = JsonNode.Parse(text)!["nextStep"]?.GetValue<string>() ?? text;
        var line = text.Split('\n').Select(each => each.Split(", or ")[0]).LastOrDefault(each => each.Contains("--cursor " + cursor, StringComparison.Ordinal));
        Assert.True(line is not null, "no hint names the cursor:\n" + text);
        var start = line.IndexOf("motif ", StringComparison.Ordinal);
        if (start >= 0)
            return Regex.Matches(line[(start + 6)..].TrimEnd(), "\"((?:[^\"\\\\]|\\\\.)*)\"|(\\S+)")
                .Select(match => match.Groups[2].Success ? match.Groups[2].Value : match.Groups[1].Value.Replace("\\\"", "\""))
                .ToArray();
        return WithCursor(previous, cursor);
    }

    private static string[] WithCursor(string[] previous, string cursor)
    {
        var at = Array.IndexOf(previous, "--cursor");
        var kept = at < 0 ? previous : [.. previous[..at], .. previous[(at + 2)..]];
        return [.. kept, "--cursor", cursor];
    }
}
