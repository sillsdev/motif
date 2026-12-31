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
