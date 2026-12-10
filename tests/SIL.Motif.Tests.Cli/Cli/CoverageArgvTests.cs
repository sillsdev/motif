using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary><c>coverage</c> through the released executable: JSON and text goldens, usage and refusals.</summary>
public sealed class CoverageArgvTests : IDisposable
{
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Header = "word\ttokens\tstate\texpected_readings\tclass\tevidence\tprovenance\tgrammar_revision";
    private const string Alpha = "11111111-0000-0000-0000-000000000001";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-coverage-argv-" + Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot = Path.Combine(Path.GetTempPath(), "motif-coverage-worker-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly string _ledger;
    private readonly string _sidecar;
    private readonly string _frequency;

    public CoverageArgvTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_workerRoot);
        _project = Path.Combine(_root, "p.fwdata");
        File.WriteAllText(_project, "<languageproject>\n<rt class=\"LangProject\" guid=\"" + Alpha + "\">\n</rt>\n</languageproject>\n");
        _ledger = Path.Combine(_root, "ledger.tsv");
        _sidecar = Path.Combine(_root, "ledger.meta.json");
        _frequency = Path.Combine(_root, "freq.tsv");
        File.WriteAllText(_ledger, Header + "\n" + string.Concat(new[]
        {
            Row("alpha", 3, "Unverified", "", ""), Row("beta", 2, "Open", "", "compounding"),
            Row("gamma", 4, "Disposition", "a place", "name"), Row("delta", 1, "Open", "", "clitic"),
        }.Select(row => row + "\n")));
        File.WriteAllText(_sidecar,
            "{\"tokenizerId\":\"t@1\",\"tokenizerSha256\":\"" + Pin + "\",\"fold\":\"none\",\"normalization\":\"NFC\"," +
            "\"sourceIds\":[\"s1\"],\"scopeFilter\":\"all\",\"frequencySource\":\"freq.tsv\",\"grammarRevision\":\"rev-a\"," +
            "\"rowCount\":4,\"tokenSum\":10}");
        File.WriteAllText(_frequency, string.Concat(new[] { ("alpha", 3), ("beta", 2), ("gamma", 4), ("delta", 1) }
            .Select(item => $"{item.Item1}\t{item.Item2}\n")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_workerRoot, recursive: true); } catch (IOException) { }
    }

    private static string Row(string word, int tokens, string state, string evidence, string cls) =>
        string.Join('\t', word, tokens, state, "", cls, evidence, "p", "rev-a");

    private string[] Files => ["--project", _project, "--ledger", _ledger, "--sidecar", _sidecar, "--frequency", _frequency];

    private Task<CliProcessResult> Run(params string[] arguments) =>
        CliProcess.RunAsync(_workerRoot, null, false, ["coverage", .. arguments]);

    private static void Matches(string golden, string actual)
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        var path = Path.Combine(repositoryRoot, "tests", "SIL.Motif.Tests.Cli", "Golden", golden);
        if (Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1") File.WriteAllText(path, actual);
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
    }

    private static CoverageResponse Response(bool tokens)
    {
        static CoverageTally T(long types, long tokens) => new(types, tokens);
        static CoverageCurrentStale S(CoverageTally current, CoverageTally stale) => new(current, stale);
        var none = S(T(0, 0), T(0, 0));
        static CoverageDoneTest Test(string verdict, params string[] reasons) => new(verdict, reasons, new Dictionary<string, long>());
        return new(1, new("rev-a", new string('1', 64), new string('2', 64), "t@1"),
            new("sha256:" + new string('a', 64), true, 12.5, 4, 1, 1, 1, 0),
            new("unmeasured", Test("unmeasured", "parse-failed"), Test("unmeasured", "audit-sample-absent"), Test("unmeasured", "protected-set-absent")),
            new(S(T(1, 3), T(0, 0)), none, S(T(1, 4), T(0, 0)), S(T(1, 2), T(1, 1)), none, S(T(1, 2), T(0, 0))),
            new(T(1, 2), T(1, 1), new Dictionary<string, CoverageMechanismCount> { ["compounding"] = new(1, 1, 0) },
                [new CoverageRankedOpen("beta", 2, "compounding", false)], 1, 1, null),
            Ambiguity(), Gold(), tokens ? 0.1 : null);
    }

    // Four parsed types: Expected with 2 Readings, Unverified with 1, and two in other states.
    private static CoverageAmbiguity Ambiguity()
    {
        static CoverageTally T(long types, long tokens) => new(types, tokens);
        static CoverageAmbiguityCount C(CoverageTally parsed, CoverageTally ambiguous, CoverageTally single, CoverageTally unmeasured) =>
            new(parsed, ambiguous, single, unmeasured,
                new(parsed.Types == 0 ? null : (double)ambiguous.Types / parsed.Types, parsed.Tokens == 0 ? null : (double)ambiguous.Tokens / parsed.Tokens));
        return new("sha256:" + new string('a', 64), "types the live parse analysed",
            C(T(4, 10), T(1, 3), T(2, 5), T(1, 2)), C(T(1, 3), T(1, 3), T(0, 0), T(0, 0)), C(T(1, 2), T(0, 0), T(1, 2), T(0, 0)),
            C(T(2, 5), T(0, 0), T(1, 3), T(1, 2)));
    }

    // A gold set of 10 types and 40 running words, and an audit sample of 2,000 occurrences.
    private static CoverageGold Gold()
    {
        static CoverageTally T(long types, long tokens) => new(types, tokens);
        static CoverageShare S(double types, double tokens) => new(types, tokens);
        var set = new CoverageGoldSet(T(10, 40), T(5, 24), T(2, 8), T(1, 4), T(1, 2), T(1, 2),
            S(0.5, 0.6), S(0.2, 0.2), S(0.1, 0.1), S(0.1, 0.05), S(0.1, 0.05));
        return new("sha256:" + new string('a', 64), "ledger types with expected Readings", set,
            new CoverageAuditAccuracy(new(2000, 1950, 10, 20, 10, 10, 0.975, 0.005, 0.01, 0.005, 0.005),
                new CoverageAuditTypes(1000, 960, 10, 15, 5, 10, 0.96, 0.01, 0.015, 0.005, 0.01)));
    }

    [Fact]
    public void JsonOutputMatchesItsGolden()
    {
        var json = ProjectionJson.Serialize(Response(tokens: false));

        Matches("coverage.json", json.Replace("\r\n", "\n", StringComparison.Ordinal));
        var root = JsonDocument.Parse(json).RootElement;
        Assert.Equal("rev-a", root.GetProperty("stamp").GetProperty("ledgerRevision").GetString());
        Assert.False(root.GetProperty("stamp").TryGetProperty("grammarRevision", out _));
        Assert.False(root.GetProperty("measured").TryGetProperty("source", out _));
        Assert.Equal(1, root.GetProperty("measured").GetProperty("wordsFailed").GetInt64());
        Assert.True(!root.TryGetProperty("tokenShare", out var share) || share.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public void TextOutputMatchesItsGoldenAndPrintsNoTokenPercentage()
    {
        var text = SIL.Motif.Cli.Rendering.CoverageRenderer.Render(Response(tokens: true));

        Matches("coverage.txt", text.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.DoesNotContain("%", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TokensAddsTheTokenShareToJson()
    {
        var root = JsonDocument.Parse(ProjectionJson.Serialize(Response(tokens: true))).RootElement;

        Assert.Equal(0.1, root.GetProperty("tokenShare").GetDouble(), 6);
    }

    [Fact]
    public async Task AProjectWithNoLiveParseIsRefusedNotReportedStale()
    {
        var result = await Run([.. Files, "--json"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("\"measured\"", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--ledger")]
    [InlineData("--sidecar")]
    [InlineData("--frequency")]
    public async Task AMissingInputFlagPrintsTheUsage(string omitted)
    {
        var arguments = Files.ToList();
        var at = arguments.IndexOf(omitted);
        arguments.RemoveRange(at, 2);

        var result = await Run([.. arguments]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("coverage --project <fwdata> --ledger <tsv>", result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownFlagAndABadLimitPrintUsage()
    {
        Assert.NotEqual(0, (await Run([.. Files, "--bogus", "x"])).ExitCode);
        var limit = await Run([.. Files, "--limit", "many"]);
        Assert.NotEqual(0, limit.ExitCode);
        Assert.Contains("--limit must be a positive integer", limit.Error + limit.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMalformedLedgerIsRefusedWithACoverageCode()
    {
        File.WriteAllText(_ledger, Header.Replace("tokens", "count") + "\n");

        var result = await Run([.. Files, "--json"]);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        Assert.Contains("coverage.bad-header", result.Error + result.Output, StringComparison.Ordinal);
    }
}
