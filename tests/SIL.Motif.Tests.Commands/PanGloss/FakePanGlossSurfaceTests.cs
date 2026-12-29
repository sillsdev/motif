using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Generator;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>Checks emitted requests against the executable's declared surface without opening a project.</summary>
public sealed class FakePanGlossSurfaceTests
    : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-pangloss-surface-");

    public FakePanGlossSurfaceTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task MissingExecutableIsInvalidThroughTheSurfaceCheck()
    {
        var result = await CheckSurfaceAsync(
            Path.Combine(_root, "missing", FakeParser.ExecutableFileName), CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains("could not start --describe", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APathThatCannotStartIsInvalidThroughTheSurfaceCheck()
    {
        var directory = Path.Combine(_root, "not-an-executable");
        Directory.CreateDirectory(directory);

        var result = await CheckSurfaceAsync(directory, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains("could not start --describe", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADescribeTimeoutIsInvalidAndTheChildIsContained()
    {
        var executable = FakeParser.CopyWithSentinel(
            Path.Combine(_root, "describe-hang"), "_fake-pangloss-describe-hang");

        Assert.Equal(15, PanGlossSurface.DefaultDescriptionCapSeconds);
        var result = await CheckSurfaceAsync(executable, CancellationToken.None,
            descriptionCap: TimeSpan.FromSeconds(1));

        Assert.False(result.IsValid);
        Assert.Contains("did not finish within 1 second", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANonZeroDescribeExitIsInvalidThroughTheSurfaceCheck()
    {
        var executable = FakeParser.CopyWithSentinel(
            Path.Combine(_root, "describe-fail"), "_fake-pangloss-describe-fail");

        var result = await CheckSurfaceAsync(executable, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains("--describe exited 17", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnparseableDescribeOutputIsInvalidThroughTheSurfaceCheck()
    {
        var executable = FakeParser.CopyWithSentinel(
            Path.Combine(_root, "describe-malformed"), "_fake-pangloss-describe-malformed");

        var result = await CheckSurfaceAsync(executable, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains("returned invalid JSON", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWrongDescriptionIsInvalidThroughTheSurfaceCheck()
    {
        var executable = FakeParser.CopyWithWrongDescription(Path.Combine(_root, "wrong-description"));

        var result = await CheckSurfaceAsync(executable, CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.Contains("version 2", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AValidDescriptionIsValidThroughTheSurfaceCheck()
    {
        var executable = FakeParser.Copy(Path.Combine(_root, "valid"));

        var result = await CheckSurfaceAsync(executable, CancellationToken.None);

        Assert.True(result.IsValid, result.Message);
        Assert.Equal(string.Empty, result.Message);
    }

    [Fact]
    public async Task APreCancelledTokenIsPropagatedThroughTheSurfaceCheck()
    {
        var executable = FakeParser.Copy(Path.Combine(_root, "cancelled"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            CheckSurfaceAsync(executable, cancellation.Token));
    }

    [Fact]
    public async Task FakeDescriptionNamesExactlyItsDispatchCommands()
    {
        using var description = await Describe(FakeParser.ExecutablePath);
        Assert.Equal("pangloss.describe", description.RootElement.GetProperty("schema").GetString());
        Assert.Equal(2, description.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("pangloss", description.RootElement.GetProperty("binary").GetString());
        AssertFactsIdentity(description.RootElement.GetProperty("facts"));
        var commands = Commands(description);
        Assert.Equal(new[] { "batch", "facts", "generate", "grammar-health", "import", "parse", "screen", "serve" },
            commands.Keys.OrderBy(name => name));
        AssertRequestsMatch(commands);
        AssertTraceCommandIsDeclared(commands);
    }


    [Fact]
    public void ScreenRequestPassesItsQueriesAndBothOutputFiles()
    {
        var start = new ProcessStartInfo();

        new PanGlossRequest.Screen("project.fwdata", "words.tsv", "queries.json", "rows.jsonl", "summary.json")
            .AddArguments(start, "scratch");

        Assert.Equal(new[] { "screen", "project.fwdata", "words.tsv", "--query", "queries.json", "--out", "rows.jsonl",
            "--summary-out", "summary.json" }, start.ArgumentList);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryBatchRequestAsksForEveryWord(bool workColumns)
    {
        var start = new ProcessStartInfo();
        using var temp = TestTempDirectory.Create("motif-max-words-");

        new PanGlossRequest.Batch("project.fwdata", ["motifa"], null) { WorkColumns = workColumns }
            .AddArguments(start, temp.Combine("."));

        var arguments = start.ArgumentList.ToList();
        Assert.Equal("all", arguments[arguments.IndexOf("--max-words") + 1]);
    }

    [Fact]
    public void APlainScreenRequestSendsNoQueriesFile()
    {
        var start = new ProcessStartInfo();

        new PanGlossRequest.Screen("project.fwdata", "words.tsv", null, "rows.jsonl", "summary.json").AddArguments(start, "scratch");

        Assert.Equal(new[] { "screen", "project.fwdata", "words.tsv", "--out", "rows.jsonl", "--summary-out", "summary.json" },
            start.ArgumentList);
    }

    [Fact]
    public void ScreenRequestPassesItsDeadlineOnlyWhenOneIsSet()
    {
        var start = new ProcessStartInfo();

        new PanGlossRequest.Screen("project.fwdata", "words.tsv", "queries.json", "rows.jsonl", "summary.json", 90_000)
            .AddArguments(start, "scratch");

        Assert.Equal(new[] { "--summary-out", "summary.json", "--deadline-ms", "90000" }, start.ArgumentList.TakeLast(4));
    }

    [Fact]
    public void ScreenRequestPassesItsCacheDirOnlyWhenSet()
    {
        var withCache = new ProcessStartInfo();
        new PanGlossRequest.Screen("project.fwdata", "words.tsv", "queries.json", "rows.jsonl", "summary.json", CacheDir: "/tmp/screen-cache")
            .AddArguments(withCache, "scratch");
        Assert.Equal(new[] { "--summary-out", "summary.json", "--cache-dir", "/tmp/screen-cache" }, withCache.ArgumentList.TakeLast(4));

        var blankCache = new ProcessStartInfo();
        new PanGlossRequest.Screen("project.fwdata", "words.tsv", "queries.json", "rows.jsonl", "summary.json", CacheDir: "")
            .AddArguments(blankCache, "scratch");
        Assert.DoesNotContain("--cache-dir", blankCache.ArgumentList);
    }

    [Fact]
    public void GrammarHealthRequestWritesItsReportToStandardOutput()
    {
        var request = new PanGlossRequest.GrammarHealth("project.fwdata", "project");
        var start = new ProcessStartInfo();

        request.AddArguments(start, "scratch");

        Assert.Equal(new[] { "grammar-health", "project.fwdata", "--fw-project", "project", "--stored-analyses", "bounded" },
            start.ArgumentList);
    }

    [Theory]
    [InlineData(StoredAnalysisComparison.Budget, "bounded")]
    [InlineData(StoredAnalysisComparison.All, "all")]
    [InlineData(StoredAnalysisComparison.Off, "off")]
    public void GrammarHealthRequestPassesEachStoredAnalysisChoiceToPanGloss(StoredAnalysisComparison mode, string word)
    {
        var request = new PanGlossRequest.GrammarHealth("project.fwdata", "project", mode);
        var start = new ProcessStartInfo();

        request.AddArguments(start, "scratch");

        Assert.Equal(new[] { "grammar-health", "project.fwdata", "--fw-project", "project", "--stored-analyses", word },
            start.ArgumentList);
    }

    [Fact]
    public void AnUnknownStoredAnalysisChoiceIsRefusedBeforePanGlossStarts()
    {
        var request = new PanGlossRequest.GrammarHealth("project.fwdata", "project", (StoredAnalysisComparison)9);

        Assert.Throws<ArgumentException>(() => request.Validate());
    }

    internal static Dictionary<string, JsonElement> Commands(JsonDocument document) =>
        document.RootElement.GetProperty("commands").EnumerateArray()
            .ToDictionary(command => command.GetProperty("name").GetString()!, command => command);

    internal static void AssertRequestsMatch(
        IReadOnlyDictionary<string, JsonElement> commands, bool includeFacts = true, bool includeGenerate = false)
    {
        PanGlossRequest[] requests =
        [
            new PanGlossRequest.Batch("project.fwdata", ["motifa"], TimeSpan.FromSeconds(1)),
            new PanGlossRequest.Facts("snapshot.json", "{}", "facts-artifact"),
            new PanGlossRequest.Import("project.fwdata", "grammar.json"),
            new PanGlossRequest.ImportDigest("project.fwdata"),
            new PanGlossRequest.GenerateRequests("project.fwdata", [], "rows.jsonl"),
            new PanGlossRequest.GrammarHealth("project.fwdata", "project")
                { SnapshotPath = "grammar.json", FactsContextJson = "{}", FactsLight = true },
            new PanGlossRequest.Screen("project.fwdata", "words.tsv", "queries.json", "rows.jsonl", "summary.json", 90_000, "cache"),
            new PanGlossRequest.Trace("project.fwdata", "motifa")
                { ParserWorkLimit = SIL.Motif.Contract.Assess.ParserWorkLimit.Default },
        ];
        if (!includeFacts) requests = requests.Where(request => request is not PanGlossRequest.Facts).ToArray();
        // The fake parser does not advertise generate; the real description does, with --requests and --out.
        if (!includeGenerate) requests = requests.Where(request => request is not PanGlossRequest.GenerateRequests).ToArray();
        // Trace and why-not requests are checked elsewhere; the fake parser does not advertise why-not.
        var requestTypes = typeof(PanGlossRequest).GetNestedTypes()
            .Where(type => typeof(PanGlossRequest).IsAssignableFrom(type) && type != typeof(PanGlossRequest.Trace) &&
                type != typeof(PanGlossRequest.RejectionTrace) && type != typeof(PanGlossRequest.PhonologyExamples) &&
                type != typeof(PanGlossRequest.WhyNot))
            .Where(type => includeFacts || type != typeof(PanGlossRequest.Facts))
            .Where(type => includeGenerate || type != typeof(PanGlossRequest.GenerateRequests))
            .OrderBy(type => type.Name);
        Assert.Equal(requestTypes, requests.Where(request => request is not PanGlossRequest.Trace)
            .Select(request => request.GetType()).OrderBy(type => type.Name));
        using var pin = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepoPaths.FindRepoRoot(), "pangloss-release.json")));
        var pinnedRequests = pin.RootElement.GetProperty("interfaces").GetProperty("requests");
        Assert.Equal(requests.Select(request => request.Subcommand).Distinct().OrderBy(name => name, StringComparer.Ordinal),
            pinnedRequests.EnumerateObject().Select(command => command.Name)
                .Where(name => includeFacts || name != "facts").Where(name => includeGenerate || name != "generate").OrderBy(name => name, StringComparer.Ordinal));
        foreach (var request in requests)
        {
            var start = new ProcessStartInfo();
            request.AddArguments(start, "scratch");
            Assert.Equal(request.Subcommand, start.ArgumentList[0]);
            Assert.True(commands.TryGetValue(request.Subcommand, out var command));
            Assert.False(command.GetProperty("hidden").GetBoolean());
            var flags = command.GetProperty("flags").EnumerateArray()
                .ToDictionary(flag => flag.GetProperty("name").GetString()!, flag => flag);
            var pinnedFlags = pinnedRequests.GetProperty(request.Subcommand);
            Assert.Equal(flags.Keys.Where(name => request.Subcommand == "batch"
                            ? name is "--out" or "--word-timeout-ms" or "--work-cap" or "--capture-cap-mib" or "--threads" or "--analyses" or "--morph-occurrences" or "--max-words" or "--screen-first"
                            : request.Subcommand == "parse"
                                ? name is "--trace" or "--json" or "--trace-details" or "--morph-occurrences" or "--work-cap"
                                : request.Subcommand == "import"
                                    ? name is "--out" or "--digest"
                                : request.Subcommand == "generate"
                                    ? name is "--requests" or "--out"
                                    : request.Subcommand == "facts"
                                        ? name is "--out" or "--context" or "--json" or "--light"
                                    : request.Subcommand == "screen"
                                        ? name is "--out" or "--summary-out" or "--query" or "--deadline-ms" or "--cache-dir"
                                    : request.Subcommand == "grammar-health" && name is "--out" or "--fw-project" or "--stored-analyses" or
                                        "--snapshot-out" or "--facts-out" or "--facts-context" or "--facts-light")
                    .OrderBy(name => name, StringComparer.Ordinal),
                pinnedFlags.EnumerateObject().Select(flag => flag.Name).OrderBy(name => name, StringComparer.Ordinal));
            foreach (var pinnedFlag in pinnedFlags.EnumerateObject())
            {
                Assert.True(flags.TryGetValue(pinnedFlag.Name, out var declaredFlag),
                    $"'{request.Subcommand}' does not declare pinned flag '{pinnedFlag.Name}'.");
                Assert.Equal(pinnedFlag.Value.GetBoolean(), declaredFlag.GetProperty("takes_value").GetBoolean());
            }
            if (request is PanGlossRequest.Trace) continue;
            var positionals = 0;
            for (var index = 1; index < start.ArgumentList.Count; index++)
            {
                var argument = start.ArgumentList[index];
                if (!argument.StartsWith("--", StringComparison.Ordinal))
                {
                    positionals++;
                    continue;
                }
                Assert.True(flags.TryGetValue(argument, out var flag),
                    $"'{request.Subcommand}' does not declare emitted flag '{argument}'.");
                if (!flag.GetProperty("takes_value").GetBoolean()) continue;
                Assert.True(++index < start.ArgumentList.Count, $"'{argument}' lacks its declared value.");
                Assert.False(start.ArgumentList[index].StartsWith("--", StringComparison.Ordinal));
            }
            var declaredPositionals = command.GetProperty("positionals").EnumerateArray()
                .Select(positional => positional.GetString()!)
                .ToArray();
            // generate's description lists the HC XML morpheme ids; a batch names only the grammar.
            var requiredPositionals = request is PanGlossRequest.GenerateRequests ? 1 : declaredPositionals.Count(positional =>
                !positional.EndsWith("?", StringComparison.Ordinal));
            Assert.InRange(positionals, requiredPositionals, declaredPositionals.Length);
        }
    }

    internal static bool HasFactsIdentity(JsonElement root) =>
        root.TryGetProperty("facts", out var facts) &&
        facts.ValueKind == JsonValueKind.Object &&
        facts.TryGetProperty("format", out var format) && format.GetString() == "pangloss-grammar-facts" &&
        facts.TryGetProperty("schemaVersion", out var schemaVersion) && schemaVersion.GetInt32() == 8 &&
        facts.TryGetProperty("applicationId", out var applicationId) && applicationId.GetInt64() == 1346848321 &&
        facts.TryGetProperty("contextSchema", out var contextFormat) && contextFormat.GetString() == "pangloss.facts-context" &&
        facts.TryGetProperty("contextSchemaVersion", out var contextVersion) && contextVersion.GetInt32() == 1;

    private static void AssertFactsIdentity(JsonElement facts)
    {
        Assert.Equal("pangloss-grammar-facts", facts.GetProperty("format").GetString());
        Assert.Equal(10, facts.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1346848321, facts.GetProperty("applicationId").GetInt64());
        Assert.Equal("pangloss.facts-context", facts.GetProperty("contextSchema").GetString());
        Assert.Equal(1, facts.GetProperty("contextSchemaVersion").GetInt32());
    }

    /// A narrower check for `parse`, skipping AssertRequestsMatch's value-adjacency walk (see its comment).
    internal static void AssertTraceCommandIsDeclared(IReadOnlyDictionary<string, JsonElement> commands)
    {
        Assert.True(commands.TryGetValue("parse", out var parse), "the description does not expose 'parse'.");
        Assert.False(parse.GetProperty("hidden").GetBoolean());
        Assert.Equal(2, parse.GetProperty("positionals").GetArrayLength());
        var flags = parse.GetProperty("flags").EnumerateArray()
            .ToDictionary(flag => flag.GetProperty("name").GetString()!, flag => flag);
        Assert.True(flags.TryGetValue("--trace", out var trace));
        Assert.True(trace.GetProperty("takes_value").GetBoolean());
        Assert.True(flags.TryGetValue("--json", out var json), "the description does not declare 'parse --json'.");
        Assert.False(json.GetProperty("takes_value").GetBoolean());
        Assert.True(flags.TryGetValue("--trace-details", out var traceDetails),
            "the description does not declare 'parse --trace-details'.");
        Assert.False(traceDetails.GetProperty("takes_value").GetBoolean());
        Assert.True(flags.TryGetValue("--trace-rejections", out var rejections),
            "the description does not declare 'parse --trace-rejections'.");
        Assert.True(rejections.GetProperty("takes_value").GetBoolean());
        Assert.True(flags.TryGetValue("--trace-max-paths", out var maxPaths),
            "the description does not declare 'parse --trace-max-paths'.");
        Assert.True(maxPaths.GetProperty("takes_value").GetBoolean());
    }

    internal static async Task<JsonDocument> Describe(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("--describe");
        var run = await TestChildren.RunAsync(start, Wait.Scaled(TimeSpan.FromMinutes(2)));
        Assert.True(run.ExitCode == 0, $"--describe exited {run.ExitCode}: {run.Error}");
        return JsonDocument.Parse(run.Output);
    }

    private static async Task<PanGlossSurfaceCheck> CheckSurfaceAsync(string executable,
        CancellationToken cancellationToken, TimeSpan? descriptionCap = null)
    {
        using var containment = PanGlossContainment.CreateJob();
        return await PanGlossSurface.CheckAsync(executable, containment, cancellationToken, descriptionCap);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
