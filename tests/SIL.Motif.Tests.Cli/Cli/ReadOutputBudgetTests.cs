using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Every Read-class verb run at default flags on a project with more than a screenful of grammar prints at most the
/// shared read budget (<see cref="ReadBudget.Bytes"/>), as text and as <c>--json</c>. A capped verb keeps its answer
/// shape and names the cursor, <c>--limit</c> and <c>--out</c> that read the rest.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ReadOutputBudgetTests(PristineProjectFixture pristine, ITestOutputHelper output) : IDisposable
{
    private const int Budget = ReadBudget.Bytes;
    private const int DuplicatePairs = 12;
    private const int StubStems = 12;
    private const int DraftOperations = 40;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-read-budget-" + Guid.NewGuid().ToString("N"));

    // Default-flag arguments per measured verb; {p} is the project, {in} an input file.
    private static readonly (string Verb, string Arguments)[] Measured =
    [
        ("show", "show d --project {p}"),
        ("warnings", "warnings --project {p}"),
        ("grammar check", "grammar check --project {p}"),
        ("proposals", "proposals --project {p} --include-set-aside"),
        ("proposal review", "proposal review --project {p}"),
        ("query forms", "query forms --project {p} --at baseline"),
        ("query subject", "query entries --project {p}"),
        ("overview", "overview --project {p}"),
        ("grammar progress", "grammar progress --project {p}"),
        ("progress", "progress --project {p}"),
        ("writing-systems", "writing-systems --project {p}"),
        ("texts list", "texts list --project {p}"),
        ("selection show", "selection show --project {p}"),
        ("selection regression show", "selection regression show --project {p}"),
        ("config show", "config show --project {p}"),
        ("project tag", "project tag --project {p}"),
        ("source list", "source list --project {p}"),
        ("current get", "current get --project {p}"),
        ("evidence list", "evidence list --project {p}"),
        ("jobs list", "jobs list"),
        ("list requests", "list requests --project {p}"),
        ("list hypotheses", "list hypotheses --project {p}"),
        ("phonology-examples list", "phonology-examples list --project {p}"),
        ("parsimony measures", "parsimony measures --project {p}"),
        ("parsimony expectations", "parsimony expectations --project {p}"),
        ("parsimony record-types", "parsimony record-types --project {p}"),
        ("disposition list", "disposition list --project {p}"),
        ("find-composer", "find-composer --goal rule"),
    ];

    // Measured on a project whose Guide holds evidence (see TheExpectedEvidenceReadsFitTheBudgetAndPageToTheEnd).
    private static readonly (string Verb, string Arguments)[] MeasuredOnEvidenceProject =
    [
        ("wordform expect list", "wordform expect list --project {p}"),
        ("wordform expect show", "wordform expect show kitabu --project {p}"),
    ];

    // Read-class verbs this project cannot reach, each with why.
    private static readonly Dictionary<string, string> NotMeasured = new()
    {
        ["guide list"] = "needs a captured Baseline holding a Guide; measured by TheGuideReadsFitTheBudgetAndPageToTheEnd",
        ["guide source list"] = "needs a captured Baseline holding a Guide Sources list",
        ["parsimony latest"] = "needs a stored parsimony report",
        ["hand-analysis check"] = "needs a hand-analysis file naming real words",
        ["record export"] = "writes a file and prints a receipt",
        ["pending-changes"] = "developer verb for the window; reads the window's pending store",
        ["review-numbers"] = "developer verb that needs a Trial's stored numbers",
        ["log"] = "developer verb; paged, see CitationsAndLogPageByLimitAndCursorAndWriteEveryRowToAFile",
        ["citations"] = "developer verb; paged, see CitationsAndLogPageByLimitAndCursorAndWriteEveryRowToAFile",
        ["evidence show"] = "needs a stored evidence subject",
        ["evidence export"] = "writes a file and prints a receipt",
        ["corpus-range"] = "developer verb that needs a registered corpus",
        ["id convert"] = "takes ids as its arguments and prints one line per id",
        ["report"] = "needs a stored report kind and subject",
        ["report --list-kinds"] = "prints the fixed list of report kinds",
        ["parsimony --rule-attempts"] = "needs a stored parsimony report",
        ["parsimony status"] = "needs a Proposal with a parsimony run",
        ["parsimony show"] = "needs a stored parsimony report",
        ["parsimony retirement-review"] = "needs a Draft retirement review",
        ["phonology-examples show"] = "needs a stored phonology example revision",
        ["phonology-examples results"] = "needs a stored phonology assessment",
        ["guide show"] = "needs a Guide section; measured by TheGuideReadsFitTheBudgetAndPageToTheEnd",
        ["guide check"] = "runs the parser over the Guide's claims",
        ["source show"] = "needs a registered source",
        ["source passage"] = "needs a registered source",
        ["source where"] = "needs a registered source",
        ["group"] = "needs an ending and a parsed word list",
        ["workset build"] = "writes a word list and needs a hypothesis",
        ["query timing"] = "needs a stored Assessment with timings",
        ["activity"] = "reads a call log, not the project",
        ["jobs wait"] = "needs a job id",
        ["jobs show"] = "needs a job id",
        ["jobs assessments"] = "needs a job id",
        ["backlog list"] = "the fixtures hold no Backlog items",
        ["backlog show"] = "needs a stored Backlog item",
        ["backlog label list"] = "the fixtures define no labels",
        ["backlog export"] = "refuses over-budget output on stdout; see AnExportOverTheReadBudgetIsRefusedOnStdout...",
        ["hypothesis neighbours"] = "needs a stored hypothesis",
        ["hypothesis report"] = "needs stored hypotheses",
        ["disposition show"] = "needs a word with a stored disposition",
        ["coverage"] = "needs a ledger, a sidecar and a frequency file",
    };

    // Verb modes still over the budget, each with why; one that now fits fails the test.
    private static readonly Dictionary<string, string> KnownOver = new()
    {
    };

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void EveryReadClassVerbIsMeasuredOrNamedWithTheReasonItIsNot()
    {
        var read = CommandCatalog.All.Where(command => command.Agent == AgentClass.Read).Select(command => command.Name)
            .Append("grammar check").ToHashSet(StringComparer.Ordinal);
        var named = Measured.Concat(MeasuredOnEvidenceProject).Select(entry => entry.Verb).Concat(NotMeasured.Keys).ToList();

        Assert.Empty(named.GroupBy(verb => verb).Where(group => group.Count() > 1).Select(group => group.Key));
        Assert.Empty(read.Except(named));
        Assert.Empty(named.Except(read));
        Assert.All(NotMeasured.Values, reason => Assert.False(string.IsNullOrWhiteSpace(reason)));
    }

    [Fact]
    public void EveryMeasuredReadVerbPrintsAtMostTheSharedReadBudgetAtDefaultFlagsInTextAndJson()
    {
        var project = PrepareProject();
        var inputFile = Path.Combine(_root, "hand-analysis.json");
        File.WriteAllText(inputFile, "{\"analyses\":[]}");
        var failures = new List<string>();
        var table = new StringBuilder();

        foreach (var (verb, template) in Measured)
        {
            var arguments = Split(template.Replace("{p}", project, StringComparison.Ordinal)
                .Replace("{in}", inputFile, StringComparison.Ordinal));
            foreach (var json in new[] { false, true })
            {
                var mode = json ? "json" : "text";
                var result = Run(json ? [.. arguments, "--json"] : arguments);
                var bytes = Encoding.UTF8.GetByteCount(result.Output) + Encoding.UTF8.GetByteCount(result.Error);
                table.AppendLine($"{verb} [{mode}] exit={result.ExitCode} bytes={bytes}");
                var key = verb + " [" + mode + "]";
                if (result.ExitCode != 0)
                    failures.Add($"{key} exited {result.ExitCode}, so its size proves nothing: " + (result.Output + result.Error)[..Math.Min(200, (result.Output + result.Error).Length)]);
                var over = bytes > Budget;
                if (over && !KnownOver.ContainsKey(key))
                    failures.Add($"{key} printed {bytes} bytes (exit {result.ExitCode}); budget is {Budget}.");
                if (!over && KnownOver.ContainsKey(key))
                    failures.Add($"{key} fits ({bytes} bytes); remove it from the known-over list.");
            }
        }

        output.WriteLine(table.ToString());
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures) + Environment.NewLine + table);
    }

    [Fact]
    public void QueryEntriesWithBibliographyColumnsStaysWithinTheReadBudget()
    {
        var project = PrepareProject(cache => BibliographySeed.Add(cache));
        var result = Run("query", "entries", "--project", project, "--select", "id,bibliography", "--where", "bibliography ~ \"kaikki@\"", "--json");
        Assert.Equal(0, result.ExitCode);
        Assert.True(Encoding.UTF8.GetByteCount(result.Output) <= Budget);
        Assert.Contains(BibliographySeed.EntryBibliography, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryFormsPagesByCursorToEveryRowAndOutWritesThemAllBeforeAnyCut()
    {
        var project = PrepareProject();
        var outFile = Path.Combine(_root, "forms.json");
        var whole = JsonNode.Parse(Run("query", "forms", "--project", project, "--at", "baseline", "--out", outFile, "--json").Output)!;
        var written = JsonNode.Parse(File.ReadAllText(outFile))!;
        var total = written["result"]!["rows"]!.AsArray().Count;
        Assert.True(total > whole["result"]!["rows"]!.AsArray().Count, "the first page must be shorter than the file");
        Assert.Equal(total, whole["out"]!["rows"]!.GetValue<int>());
        Assert.Equal(total, whole["result"]!["truncated"]!["total"]!.GetValue<int>());
        Assert.StartsWith("motif query forms --project", whole["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("--out", whole["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var arguments = new List<string> { "query", "forms", "--project", project, "--at", "baseline", "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            seen.AddRange(page["result"]!["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()));
            cursor = page["result"]!["truncated"]?["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);

        Assert.Equal(written["result"]!["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()), seen);
        Assert.Equal(7, Run("query", "forms", "--project", project, "--at", "baseline", "--limit", "7", "--json").Output
            is { } exact ? JsonNode.Parse(exact)!["result"]!["rows"]!.AsArray().Count : -1);
    }

    [Fact]
    public void GrammarProgressPagesByCursorToEveryMeasureAndOutWritesThemAll()
    {
        var project = PrepareProject();
        var outFile = Path.Combine(_root, "progress.json");
        var first = JsonNode.Parse(Run("grammar", "progress", "--project", project, "--out", outFile, "--json").Output)!;
        var written = JsonNode.Parse(File.ReadAllText(outFile))!;
        var total = written["measures"]!.AsArray().Count;
        Assert.Equal(total, first["measuresTotal"]!.GetValue<int>());
        Assert.Equal(total, first["out"]!["rows"]!.GetValue<int>());
        Assert.True(first["measures"]!.AsArray().Count < total, "the first page must be shorter than the report");
        Assert.DoesNotContain("--out", first["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var arguments = new List<string> { "grammar", "progress", "--project", project, "--limit", "5", "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            Assert.True(page["measures"]!.AsArray().Count <= 5);
            seen.AddRange(page["measures"]!.AsArray().Select(measure => measure!["id"]!.GetValue<string>()));
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);

        Assert.Equal(written["measures"]!.AsArray().Select(measure => measure!["id"]!.GetValue<string>()), seen);
        Assert.NotEqual(0, Run("grammar", "progress", "--project", project, "--cursor", "nonsense", "--json").ExitCode);
    }

    [Fact]
    public void ParsimonyMeasuresPagesByCursorThroughMeasuresThenViewsAndOutWritesThemAll()
    {
        var project = PrepareProject();
        var outFile = Path.Combine(_root, "measures.json");
        var first = JsonNode.Parse(Run("parsimony", "measures", "--project", project, "--out", outFile, "--json").Output)!;
        var written = JsonNode.Parse(File.ReadAllText(outFile))!;
        var measures = written["measures"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()).ToList();
        var views = written["views"]!.AsArray().Select(row => "view:" + row!["code"]!.GetValue<string>()).ToList();
        Assert.Equal(measures.Count, first["measuresTotal"]!.GetValue<int>());
        Assert.Equal(views.Count, first["viewsTotal"]!.GetValue<int>());
        Assert.Equal(measures.Count + views.Count, first["out"]!["rows"]!.GetValue<int>());
        Assert.True(first["measures"]!.AsArray().Count < measures.Count, "the first page must be shorter than the catalog");
        Assert.DoesNotContain("--out", first["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var arguments = new List<string> { "parsimony", "measures", "--project", project, "--limit", "7", "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            Assert.True(page["measures"]!.AsArray().Count + page["views"]!.AsArray().Count <= 7);
            seen.AddRange(page["measures"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()));
            seen.AddRange(page["views"]!.AsArray().Select(row => "view:" + row!["code"]!.GetValue<string>()));
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);

        Assert.Equal(measures.Concat(views), seen);
        Assert.NotEqual(0, Run("parsimony", "measures", "--project", project, "--cursor", "nonsense", "--json").ExitCode);
        Assert.NotEqual(0, Run("parsimony", "measures", "--project", project, "--limit", "0", "--json").ExitCode);
        var text = Run("parsimony", "measures", "--project", project).Output;
        Assert.Contains("Next: motif parsimony measures --project", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsimonyExpectationsReadsOnePageOfFourListsAndTheTotalsDescribeAllOfThem()
    {
        var negatives = Enumerable.Range(0, 3).Select(index => new ReviewedNegativeExpectation("case" + index, "j", "r", "n", "d", "en", "f" + index,
            "c", new SurfaceNegativeTarget(), null, null, null, null!, null, null, "effective", null)).ToArray();
        var readings = Enumerable.Range(0, 2).Select(index => new NativeReadingExpectation("Approved", "en", "w" + index, [], [], [], null)).ToArray();
        var issues = new[] { new ParsimonyExpectationIssue("k", "s", "code", "detail") };
        var whole = new ParsimonyExpectationProjection(ParsimonyExpectationProjection.ContractVersion, "p", "digest", negatives, readings, readings, issues);

        var page = whole.Window(2, 4);
        Assert.Equal(["f2"], page.ReviewedNegatives.Select(row => row.Form));
        Assert.Equal(2, page.ApprovedReadings.Count);
        Assert.Single(page.DisapprovedReadings);
        Assert.Empty(page.Issues);
        Assert.Equal(new ParsimonyExpectationTotals(3, 2, 2, 1), page.Totals);
        Assert.Equal("digest", page.Digest);
        Assert.Equal(ResultPaging.Cursor(6), page.NextCursor);

        var last = whole.Window(6, 4);
        Assert.Single(last.DisapprovedReadings);
        Assert.Single(last.Issues);
        Assert.Null(last.NextCursor);
        var beyond = whole.Window(100, 4);
        Assert.Equal(8, beyond.RowTotal);
        Assert.Empty(beyond.ReviewedNegatives);
        Assert.Null(beyond.NextCursor);
    }

    [Fact]
    public void QueryFormsRefusesAnOutFileThatExistsUnlessForcedAndACursorItDidNotIssue()
    {
        var project = PrepareProject();
        var outFile = Path.Combine(_root, "exists.json");
        File.WriteAllText(outFile, "kept");
        Assert.NotEqual(0, Run("query", "forms", "--project", project, "--at", "baseline", "--out", outFile, "--json").ExitCode);
        Assert.Equal("kept", File.ReadAllText(outFile));
        Assert.Equal(0, Run("query", "forms", "--project", project, "--at", "baseline", "--out", outFile, "--force", "--json").ExitCode);
        Assert.NotEqual("kept", File.ReadAllText(outFile));
        Assert.NotEqual(0, Run("query", "forms", "--project", project, "--at", "baseline", "--cursor", "nonsense", "--json").ExitCode);
    }

    [Fact]
    public void TheGuideReadsFitTheBudgetAndPageToTheEnd()
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededGdrs.Seed(cache);
            SeededGdrs.SeedBulk(cache, sections: 150, paragraphs: 60, paragraphLength: 400);
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), MachineRoot).Succeeded);

        foreach (var arguments in new[] { new[] { "guide", "list", "--project", path }, ["guide", "show", "GDR-LONG", "--project", path] })
            foreach (var json in new[] { false, true })
            {
                var result = Run(json ? [.. arguments, "--json"] : arguments);
                var bytes = Encoding.UTF8.GetByteCount(result.Output) + Encoding.UTF8.GetByteCount(result.Error);
                Assert.True(result.ExitCode == 0, result.Output + result.Error);
                Assert.True(bytes <= Budget, $"{string.Join(' ', arguments.Take(2))} [{(json ? "json" : "text")}] printed {bytes} bytes; budget is {Budget}.");
                Assert.Contains(json ? "nextCursor" : "--cursor", result.Output, StringComparison.Ordinal);
            }

        var sections = 0;
        string? cursor = null;
        do
        {
            var arguments = new List<string> { "guide", "list", "--project", path, "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            Assert.Equal(155, page["total"]!.GetValue<int>());
            sections += page["records"]!.AsArray().Count;
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        Assert.Equal(155, sections);

        var paragraphs = 0;
        cursor = null;
        do
        {
            var arguments = new List<string> { "guide", "show", "GDR-LONG", "--project", path, "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            Assert.Equal(60, page["total"]!.GetValue<int>());
            paragraphs += page["discussion"]!.AsArray().Count;
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        Assert.Equal(60, paragraphs);

        var outFile = Path.Combine(_root, "guide.json");
        var written = JsonNode.Parse(Run("guide", "list", "--project", path, "--out", outFile, "--json").Output)!;
        Assert.Equal(155, JsonNode.Parse(File.ReadAllText(outFile))!["records"]!.AsArray().Count);
        Assert.Equal(155, written["out"]!["rows"]!.GetValue<int>());
        Assert.NotEqual(0, Run("guide", "list", "--project", path, "--cursor", "nonsense", "--json").ExitCode);
        Assert.NotEqual(0, Run("guide", "show", "GDR-LONG", "--project", path, "--format", "fw-md", "--limit", "5").ExitCode);
        var overBudget = Run("guide", "show", "GDR-LONG", "--project", path, "--format", "fw-md");
        Assert.NotEqual(0, overBudget.ExitCode);
        Assert.Contains("read budget", overBudget.Output + overBudget.Error, StringComparison.Ordinal);
        Assert.Contains("--out <file>", overBudget.Output + overBudget.Error, StringComparison.Ordinal);
        Assert.Contains("guide edit GDR-LONG --from-file", overBudget.Output + overBudget.Error, StringComparison.Ordinal);
        var markdownFile = Path.Combine(_root, "long.md");
        var wroteMarkdown = Run("guide", "show", "GDR-LONG", "--project", path, "--format", "fw-md", "--out", markdownFile);
        Assert.True(wroteMarkdown.ExitCode == 0, wroteMarkdown.Output + wroteMarkdown.Error);
        Assert.Contains("guide edit GDR-LONG --from-file", wroteMarkdown.Output, StringComparison.Ordinal);
        var markdown = File.ReadAllText(markdownFile);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) > Budget);
        Assert.Contains("title-long", markdown, StringComparison.Ordinal);
        var exists = Run("guide", "show", "GDR-LONG", "--project", path, "--format", "fw-md", "--out", markdownFile);
        Assert.NotEqual(0, exists.ExitCode);
        Assert.Contains("Pass --force", exists.Output + exists.Error, StringComparison.Ordinal);
        Assert.Equal(0, Run("guide", "show", "GDR-LONG", "--project", path, "--format", "fw-md", "--out", markdownFile, "--force").ExitCode);
        Assert.Equal(0, Run("guide", "show", "GDR-1", "--project", path, "--format", "fw-md").ExitCode);
        Assert.Equal(60, JsonNode.Parse(Run("guide", "show", "GDR-LONG", "--project", path, "--limit", "200", "--json").Output)!["discussion"]!.AsArray().Count);
    }

    [Fact]
    public void TheExpectedEvidenceReadsFitTheBudgetAndPageToTheEnd()
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededGdrs.Seed(cache);
            var guide = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
                .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-2").Guid;
            var note = new string('n', GuideEvidenceBlock.MaxNote);
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            SeededEvidence.Add(cache, "GDR-2", new GuideEvidenceBlock(GuideEvidenceBlock.Expected, "cli:person", GuideEvidenceBlock.PersonClass,
                start, [guide], note, Enumerable.Range(0, 80).Select(i => new GuideEvidenceRow("w" + i.ToString("D3"), null, [])).ToArray()));
            for (var older = 0; older < 30; older++)
                SeededEvidence.Add(cache, "GDR-2", new GuideEvidenceBlock(GuideEvidenceBlock.Expected, "cli:person", GuideEvidenceBlock.PersonClass,
                    start.AddDays(older + 1), [guide], note, [new GuideEvidenceRow("kitabu", null, [])]));
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), MachineRoot).Succeeded);

        foreach (var (verb, template) in MeasuredOnEvidenceProject)
            foreach (var json in new[] { false, true })
            {
                var arguments = Split(template.Replace("{p}", path, StringComparison.Ordinal));
                var result = Run(json ? [.. arguments, "--json"] : arguments);
                var bytes = Encoding.UTF8.GetByteCount(result.Output) + Encoding.UTF8.GetByteCount(result.Error);
                Assert.True(result.ExitCode == 0, result.Output + result.Error);
                Assert.True(bytes <= Budget, $"{verb} [{(json ? "json" : "text")}] printed {bytes} bytes; budget is {Budget}.");
                Assert.Contains(json ? "nextCursor" : "--cursor", result.Output, StringComparison.Ordinal);
            }

        var rows = 0;
        string? cursor = null;
        do
        {
            var arguments = new List<string> { "wordform", "expect", "list", "--project", path, "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            rows += page["items"]!.AsArray().Count;
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        Assert.Equal(81, rows);

        var older2 = 0;
        cursor = null;
        do
        {
            var arguments = new List<string> { "wordform", "expect", "show", "kitabu", "--project", path, "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            older2 += page["superseded"]!.AsArray().Count;
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        Assert.Equal(29, older2);
    }

    [Fact]
    public void ADefaultPageNamesTheTotalAndItsCursorAndTheCursorsReachEveryOperation()
    {
        var project = PrepareProject();
        var every = JsonNode.Parse(Run("show", "d", "--project", project, "--limit", "200", "--json").Output)!;
        var total = every["operationTotal"]!.GetValue<int>();

        var seen = 0;
        string? cursor = null;
        do
        {
            var arguments = new List<string> { "show", "d", "--project", project, "--json" };
            if (cursor is not null) arguments.AddRange(["--cursor", cursor]);
            var page = JsonNode.Parse(Run([.. arguments]).Output)!;
            Assert.Equal(total, page["operationTotal"]!.GetValue<int>());
            seen += page["operations"]!.AsArray().Count;
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);

        Assert.Equal(total, seen);
        Assert.Contains("--cursor", Run("show", "d", "--project", project).Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("proposals", "proposals")]
    [InlineData("warnings", "findings")]
    public void OutWritesTheRowsOfTheLimitedPageOrEveryRowWithNoLimitAndAnswersWithItsReceipt(string verb, string rows)
    {
        var project = PrepareProject();
        var all = Path.Combine(_root, verb + "-all.json");
        var whole = JsonNode.Parse(Run(verb, "--project", project, "--out", all, "--json").Output)!;
        var everything = JsonNode.Parse(File.ReadAllText(all))!;
        var total = everything[rows]!.AsArray().Count;
        Assert.True(total > 1);
        Assert.Equal(total, whole["out"]!["rows"]!.GetValue<int>());

        var file = Path.Combine(_root, verb + "-page.json");
        var page = JsonNode.Parse(Run(verb, "--project", project, "--limit", "1", "--out", file, "--json").Output)!;
        var written = JsonNode.Parse(File.ReadAllText(file))!;

        Assert.Single(page[rows]!.AsArray());
        Assert.Single(written[rows]!.AsArray());
        Assert.Equal(page[rows]![0]!.ToJsonString(), written[rows]![0]!.ToJsonString());
        Assert.Equal(1, page["out"]!["rows"]!.GetValue<int>());
        Assert.NotNull(written["nextCursor"]);
        Assert.Equal(file, page["out"]!["path"]!.GetValue<string>());
        Assert.StartsWith("sha256:", page["out"]!["sha256"]!.GetValue<string>(), StringComparison.Ordinal);

        var second = Path.Combine(_root, verb + "-second.json");
        var cursor = page["nextCursor"]!.GetValue<string>();
        var next = JsonNode.Parse(Run(verb, "--project", project, "--limit", "1", "--cursor", cursor, "--out", second, "--json").Output)!;
        Assert.Equal(next[rows]![0]!.ToJsonString(), JsonNode.Parse(File.ReadAllText(second))![rows]![0]!.ToJsonString());
        Assert.Equal(everything[rows]![1]!.ToJsonString(), next[rows]![0]!.ToJsonString());

        var again = Run(verb, "--project", project, "--out", file, "--json");
        Assert.NotEqual(0, again.ExitCode);
        Assert.Contains("exists", again.Output + again.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryFormsOutHonoursLimitAndCursorAndGrammarProgressDoesToo()
    {
        var project = PrepareProject();
        var forms = Path.Combine(_root, "forms-limit.json");
        var page = JsonNode.Parse(Run("query", "forms", "--project", project, "--at", "baseline", "--limit", "3", "--out", forms, "--json").Output)!;
        var written = JsonNode.Parse(File.ReadAllText(forms))!;
        Assert.Equal(3, written["result"]!["rows"]!.AsArray().Count);
        Assert.Equal(3, page["out"]!["rows"]!.GetValue<int>());
        Assert.Equal(page["result"]!["rows"]!.ToJsonString(), written["result"]!["rows"]!.ToJsonString());
        Assert.True(written["result"]!["truncated"]!["total"]!.GetValue<int>() > 3);

        var progress = Path.Combine(_root, "progress-limit.json");
        var first = JsonNode.Parse(Run("grammar", "progress", "--project", project, "--limit", "2", "--out", progress, "--json").Output)!;
        var measures = JsonNode.Parse(File.ReadAllText(progress))!;
        Assert.Equal(2, measures["measures"]!.AsArray().Count);
        Assert.Equal(2, first["out"]!["rows"]!.GetValue<int>());
        Assert.Equal(first["measures"]!.ToJsonString(), measures["measures"]!.ToJsonString());
        Assert.Equal(first["measuresTotal"]!.GetValue<int>(), measures["measuresTotal"]!.GetValue<int>());
        Assert.NotNull(measures["nextCursor"]);
    }

    private string PrepareProject(Action<LcmCache>? seed = null)
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            AddEntryHygieneFindings(cache);
            seed?.Invoke(cache);
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }

        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), MachineRoot).Succeeded);
        Assert.Equal(0, Run("grammar", "check", "--project", path).ExitCode);
        Assert.Equal(0, Run("new", "--project", path, "--draft", "d").ExitCode);
        var intents = Path.Combine(_root, "intents.json");
        File.WriteAllText(intents, JsonSerializer.Serialize(new
        {
            intents = Enumerable.Range(0, DraftOperations).Select(i => new
            {
                verb = "compose-author-phoneme",
                intent = new { name = "phoneme " + i, representations = new[] { "p" + i } },
            }),
        }));
        var composed = Run("compose-batch", "--project", path, "--draft", "d", "--intents", intents);
        Assert.True(composed.ExitCode == 0, composed.Output + composed.Error);
        for (var proposal = 0; proposal < 12; proposal++) FinalizedProposal(path, "p" + proposal);
        for (var i = 0; i < 12; i++)
            Assert.Equal(0, Run("request", "create", "--project", path, "--kind", "word", "--target", "w" + i,
                "--label", "a request label long enough to take space " + i).ExitCode);
        return path;
    }

    private void FinalizedProposal(string path, string name)
    {
        var created = Run("new", "--project", path, "--draft", name, "--label", "Proposal " + name + " with a label of ordinary length");
        Assert.True(created.ExitCode == 0, created.Output + created.Error);
        const string marker = "proposalId: ";
        var id = created.Output[(created.Output.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..].Split('\n')[0].Trim();
        var intents = Path.Combine(_root, name + ".json");
        File.WriteAllText(intents, JsonSerializer.Serialize(new
        {
            intents = Enumerable.Range(0, 3).Select(i => new
            {
                verb = "compose-author-phoneme",
                intent = new { name = name + " phoneme " + i, representations = new[] { name + i } },
            }),
        }));
        Assert.Equal(0, Run("compose-batch", "--project", path, "--draft", name, "--intents", intents).ExitCode);
        var rationale = Run("proposal", "rationale", id, "--project", path, "--text", "A rationale for " + name);
        Assert.True(rationale.ExitCode == 0, rationale.Output + rationale.Error);
        var finalized = Run("finalize", "--project", path, "--draft", name);
        Assert.True(finalized.ExitCode == 0, finalized.Output + finalized.Error);
    }

    private static void AddEntryHygieneFindings(LcmCache cache)
    {
        var services = cache.ServiceLocator;
        var vernWs = cache.DefaultVernWs;
        var analWs = cache.DefaultAnalWs;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var stemType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            var noun = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
            noun.Name.set_String(analWs, "Noun");
            for (var i = 0; i < StubStems; i++)
                MakeEntry(cache, stemType, noun, "q" + (char)('a' + i), "= see another entry " + i, vernWs, analWs);
            for (var i = 0; i < DuplicatePairs; i++)
                for (var copy = 0; copy < 2; copy++)
                    MakeEntry(cache, stemType, noun, "dupe" + (char)('a' + i) + "x", "same gloss " + i, vernWs, analWs);
        });
    }

    private static void MakeEntry(
        LcmCache cache, IMoMorphType stemType, IPartOfSpeech pos, string form, string gloss, int vernWs, int analWs)
    {
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryFactory>().Create();
        var lexemeForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
        entry.LexemeFormOA = lexemeForm;
        lexemeForm.MorphTypeRA = stemType;
        lexemeForm.Form.set_String(vernWs, form);
        var msa = services.GetInstance<IMoStemMsaFactory>().Create();
        entry.MorphoSyntaxAnalysesOC.Add(msa);
        msa.PartOfSpeechRA = pos;
        var sense = services.GetInstance<ILexSenseFactory>().Create();
        entry.SensesOS.Add(sense);
        sense.Gloss.set_String(analWs, gloss);
        sense.MorphoSyntaxAnalysisRA = msa;
    }

    private string MachineRoot => Path.Combine(_root, "machine");

    private CliProcessResult Run(params string[] arguments) =>
        CliInProcess.Run(MachineRoot, FakeParser.ExecutablePath, true, arguments);

    private static string[] Split(string commandLine) => commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
