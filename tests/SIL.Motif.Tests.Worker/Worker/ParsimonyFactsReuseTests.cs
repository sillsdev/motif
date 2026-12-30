using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using Xunit;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Tests.Worker;

public sealed class ParsimonyFactsReuseTests : IDisposable
{
    private readonly string _root = Path.Combine(TestTempDirectory.RunRoot, "pfr-" + Guid.NewGuid().ToString("N")[..8]);

    public ParsimonyFactsReuseTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string CreateProject(string name = "proj", string content = "<languageproject />")
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".fwdata");
        File.WriteAllText(path, content);
        return path;
    }

    private static BaselineToken Token(string id = "1") =>
        new("p", "sha256:" + new string('a', 64), id, "2026-01-01T00:00:00Z",
            "sha256:" + new string(id[0], 64));

    private static HumanJudgmentLineageProjection Rulings(string digest = "d1",
        string snapshotDigest = "s1", string capability = "available") =>
        new("p", capability, "", snapshotDigest, digest, [], [], []);

    private sealed class CountingInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public List<PanGlossRequest> Requests { get; } = [];

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            Requests.Add(request);
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    [Fact]
    public async Task SummaryCacheReusesUnchangedInputsAndMatchesFreshFindings()
    {
        var fwData = CreateProject();
        var cacheDir = Path.Combine(_root, "cache");
        var cache = new ParsimonySummaryCache(cacheDir, parserKey: _ => "parser-v1");
        using var inner = new PanGlossInvoker(FakeParser.ExecutablePath);
        var counting = new CountingInvoker(inner);
        var request = new ParsimonySummaryRequest(fwData, Token(), Rulings(), Automatic: true,
            ParserPath: FakeParser.ExecutablePath, Cache: cache);

        var first = await ParsimonySummaryRunner.RunAsync(counting, request);
        var second = await ParsimonySummaryRunner.RunAsync(counting, request);

        Assert.Null(first.Failure);
        Assert.Null(second.Failure);
        Assert.Single(counting.Requests);
        Assert.Equal(JsonSerializer.Serialize(first.Summary, MotifJson.CreateOptions()),
            JsonSerializer.Serialize(second.Summary, MotifJson.CreateOptions()));

        // A new cache instance backed by the same directory hits without running PanGloss.
        var reloaded = new ParsimonySummaryCache(cacheDir, parserKey: _ => "parser-v1");
        var third = await ParsimonySummaryRunner.RunAsync(counting, request with { Cache = reloaded });

        Assert.Null(third.Failure);
        Assert.Single(counting.Requests);
        Assert.Equal(JsonSerializer.Serialize(first.Summary, MotifJson.CreateOptions()),
            JsonSerializer.Serialize(third.Summary, MotifJson.CreateOptions()));
    }

    [Fact]
    public async Task SummaryCacheInvalidatesWhenFwDataOrLdmlOrParserOrRulingsChange()
    {
        var fwData = CreateProject();
        var ldmlDir = Path.Combine(Path.GetDirectoryName(fwData)!, "WritingSystemStore");
        Directory.CreateDirectory(ldmlDir);
        var ldml = Path.Combine(ldmlDir, "qaa.ldml");
        File.WriteAllText(ldml, "<ldml v='1' />");

        var parserKey = "parser-v1";
        var cache = new ParsimonySummaryCache(Path.Combine(_root, "cache"), parserKey: _ => parserKey);
        using var inner = new PanGlossInvoker(FakeParser.ExecutablePath);
        var counting = new CountingInvoker(inner);
        var baseRequest = new ParsimonySummaryRequest(fwData, Token(), Rulings(), Automatic: true,
            ParserPath: FakeParser.ExecutablePath, Cache: cache);

        await ParsimonySummaryRunner.RunAsync(counting, baseRequest);
        Assert.Single(counting.Requests);

        // Changing .fwdata bytes invalidates and rebuilds.
        File.WriteAllText(fwData, "<languageproject changed='1' />");
        await ParsimonySummaryRunner.RunAsync(counting, baseRequest);
        Assert.Equal(2, counting.Requests.Count);

        // Changing a sibling LDML file invalidates and rebuilds.
        File.WriteAllText(ldml, "<ldml v='2' />");
        await ParsimonySummaryRunner.RunAsync(counting, baseRequest);
        Assert.Equal(3, counting.Requests.Count);

        // Changing parser identity invalidates and rebuilds.
        parserKey = "parser-v2";
        await ParsimonySummaryRunner.RunAsync(counting, baseRequest);
        Assert.Equal(4, counting.Requests.Count);

        // Changing rulings digest invalidates and rebuilds.
        await ParsimonySummaryRunner.RunAsync(counting, baseRequest with { Judgments = Rulings(digest: "d2") });
        Assert.Equal(5, counting.Requests.Count);

        // Changing limits invalidates and rebuilds.
        await ParsimonySummaryRunner.RunAsync(counting, baseRequest with
        {
            Limits = new Dictionary<string, ParsimonyWarningLimit>(StringComparer.Ordinal)
            {
                ["P-statement-unused"] = new(99),
            },
        });
        Assert.Equal(6, counting.Requests.Count);

        // Changing known finding ids invalidates and rebuilds.
        await ParsimonySummaryRunner.RunAsync(counting, baseRequest with
        {
            Known = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                ["P-statement-unused"] = new HashSet<string>(StringComparer.Ordinal) { "f-1" },
            },
        });
        Assert.Equal(7, counting.Requests.Count);

        // Changing automatic flag invalidates and rebuilds.
        await ParsimonySummaryRunner.RunAsync(counting, baseRequest with { Automatic = false });
        Assert.Equal(8, counting.Requests.Count);
    }

    [Fact]
    public async Task SummaryCacheNeverCachesWhenParserKeyIsUnavailable()
    {
        var fwData = CreateProject();
        var cache = new ParsimonySummaryCache(parserKey: _ => null);
        var request = new ParsimonySummaryRequest(fwData, Token(), Rulings(),
            ParserPath: FakeParser.ExecutablePath, Cache: cache);

        Assert.Null(cache.TryKey(request));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task TrialParsimonyRunReusesPrefetchedFactsWithExactParityAndQueryRows()
    {
        var baseline = CreateProject("baseline");
        var candidate = CreateProject("candidate");
        var token = Token();
        var rulings = Rulings();
        using var inner = new PanGlossInvoker(FakeParser.ExecutablePath);

        // First produce an unprefetched reference run.
        var referenceInvoker = new CountingInvoker(inner);
        var reference = await new TrialParsimonyRun(referenceInvoker, FakeParser.ExecutablePath)
            .RunAsync("job/ref", new TrialParsimonySides(baseline, token, rulings, candidate, rulings),
                123, CancellationToken.None);
        Assert.Null(reference.Comparison.NotAvailableReason);
        Assert.NotNull(reference.QueryRows);
        // Baseline is now cached in parsimony-summary.json; fresh run calls PanGloss once for candidate.
        Assert.NotNull(BaselineParsimonyFile.Read(baseline, token, FakeParser.ExecutablePath));

        // Produce candidate snapshot + facts in one fused grammar-health call.
        var snapshotPath = Path.Combine(_root, "candidate.snapshot.json");
        var fusedInvoker = new CountingInvoker(inner);
        var fused = await TrialGrammarCheck.RunWithFactsAsync(fusedInvoker, "fused",
            StoredAnalysisComparison.Off, candidate, "candidate", snapshotPath,
            ParsimonyFactsContext.ForBaseline(token), CancellationToken.None);
        using var factsLease = fused.FactsLease;
        Assert.Single(fusedInvoker.Requests);
        Assert.NotNull(fused.Response);
        Assert.NotNull(fused.Facts);
        Assert.NotNull(factsLease);
        Assert.True(File.Exists(snapshotPath));

        // Running TrialParsimonyRun with those prefetched facts makes ZERO extra PanGloss calls.
        var parsimonyInvoker = new CountingInvoker(inner);
        var reused = await new TrialParsimonyRun(parsimonyInvoker, FakeParser.ExecutablePath)
            .RunAsync("job/ref", new TrialParsimonySides(baseline, token, rulings, candidate, rulings),
                123, CancellationToken.None,
                prefetchedCandidateFacts: new PrefetchedParsimonyFacts(fused.Facts!, fused.ReadInPart));

        Assert.Empty(parsimonyInvoker.Requests);
        Assert.Equal(JsonSerializer.Serialize(reference.Comparison, MotifJson.CreateOptions()),
            JsonSerializer.Serialize(reused.Comparison, MotifJson.CreateOptions()));
        Assert.NotNull(reused.QueryRows);
        Assert.Equal(reference.QueryRows!.GrammarHash, reused.QueryRows!.GrammarHash);
        Assert.Equal(reference.QueryRows.Snapshot.Forms.Count, reused.QueryRows.Snapshot.Forms.Count);
    }

    [Fact]
    public async Task TrialParsimonyRunReusesSavedSummaryWhenGrammarUnchangedAndRulingsMatch()
    {
        var baseline = CreateProject("baseline");
        var candidate = CreateProject("candidate");
        var token = Token();
        var rulings = Rulings();
        using var inner = new PanGlossInvoker(FakeParser.ExecutablePath);
        var counting = new CountingInvoker(inner);

        // Warm baseline summary once.
        var warmed = await new TrialParsimonyRun(counting, FakeParser.ExecutablePath)
            .RunAsync("job/1", new TrialParsimonySides(baseline, token, rulings, candidate, rulings),
                0, CancellationToken.None, candidateGrammarUnchanged: true);
        Assert.Null(warmed.Comparison.NotAvailableReason);
        Assert.Single(counting.Requests); // Only baseline ran; candidate reused saved summary!

        // Subsequent unchanged-grammar run hits parsimony-summary.json and makes ZERO PanGloss calls.
        var second = await new TrialParsimonyRun(counting, FakeParser.ExecutablePath)
            .RunAsync("job/2", new TrialParsimonySides(baseline, token, rulings, candidate, rulings),
                0, CancellationToken.None, candidateGrammarUnchanged: true);
        Assert.Single(counting.Requests);
        Assert.Equal(JsonSerializer.Serialize(warmed.Comparison, MotifJson.CreateOptions()),
            JsonSerializer.Serialize(second.Comparison, MotifJson.CreateOptions()));

        // When rulings differ, candidate MUST still run rather than blindly reusing saved summary.
        var changedRulings = Rulings(digest: "d2");
        await new TrialParsimonyRun(counting, FakeParser.ExecutablePath)
            .RunAsync("job/3", new TrialParsimonySides(baseline, token, rulings, candidate, changedRulings),
                0, CancellationToken.None, candidateGrammarUnchanged: true);
        Assert.Equal(2, counting.Requests.Count);
    }

    [Fact]
    public async Task TrialGrammarCheckRunWithFactsFallsBackWhenFactsContractUnsupported()
    {
        var fwData = CreateProject();
        var snapshotPath = Path.Combine(_root, "snap.json");
        var calls = 0;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                calls++;
                var health = Assert.IsType<PanGlossRequest.GrammarHealth>(request);
                if (calls == 1)
                {
                    Assert.NotNull(health.FactsContextJson);
                    Assert.True(health.FactsLight);
                    Assert.Equal(snapshotPath, health.SnapshotPath);
                    return new PanGlossOutcome.Unavailable(
                        "the description does not declare the supported grammar-facts and context identity.");
                }
                Assert.Null(health.FactsContextJson);
                Assert.False(health.FactsLight);
                return new PanGlossOutcome.Completed(MinimalGrammarHealthJson(), string.Empty, TimeSpan.Zero);
            },
        };

        var result = await TrialGrammarCheck.RunWithFactsAsync(invoker, "fallback",
            StoredAnalysisComparison.Off, fwData, "proj", snapshotPath,
            ParsimonyFactsContext.ForBaseline(Token()), CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.NotNull(result.Response);
        Assert.Null(result.Facts);
        Assert.Null(result.FactsLease);
    }

    [Fact]
    public async Task TrialGrammarCheckRunWithFactsDisposesLeaseWhenResponseCannotBeParsed()
    {
        var fwData = CreateProject();
        var scratch = Path.Combine(_root, "lease-dir");
        Directory.CreateDirectory(scratch);
        var lease = new AssessmentArtifactLease(scratch);
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed("not json", string.Empty, TimeSpan.Zero)
            {
                FactsArtifactLease = lease,
            },
        };

        await Assert.ThrowsAnyAsync<Exception>(() => TrialGrammarCheck.RunWithFactsAsync(invoker, "bad-json",
            StoredAnalysisComparison.Off, fwData, "proj", Path.Combine(_root, "snap.json"),
            ParsimonyFactsContext.ForBaseline(Token()), CancellationToken.None));

        Assert.False(Directory.Exists(scratch));
    }

    [Fact]
    public async Task TrialGrammarCheckRunWithFactsFallsBackWhenGrammarHealthFactsFlagsMissing()
    {
        var fwData = CreateProject();
        var snapshotPath = Path.Combine(_root, "snap.json");
        var calls = 0;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                calls++;
                var health = Assert.IsType<PanGlossRequest.GrammarHealth>(request);
                if (calls == 1)
                {
                    Assert.NotNull(health.FactsContextJson);
                    Assert.True(health.FactsLight);
                    return new PanGlossOutcome.Unavailable(
                        "the description does not declare 'grammar-health --facts-out'.");
                }
                Assert.Null(health.FactsContextJson);
                Assert.False(health.FactsLight);
                return new PanGlossOutcome.Completed(MinimalGrammarHealthJson(), string.Empty, TimeSpan.Zero);
            },
        };

        var result = await TrialGrammarCheck.RunWithFactsAsync(invoker, "fallback-flags",
            StoredAnalysisComparison.Off, fwData, "proj", snapshotPath,
            ParsimonyFactsContext.ForBaseline(Token()), CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.NotNull(result.Response);
        Assert.Null(result.Facts);
        Assert.Null(result.FactsLease);
    }

    [Fact]
    public void SummaryCacheDeletesTempFileWhenMoveFails()
    {
        var fwData = CreateProject();
        var cacheDir = Path.Combine(_root, "cache-move-fail");
        var cache = new ParsimonySummaryCache(cacheDir, parserKey: _ => "parser-v1");
        var request = new ParsimonySummaryRequest(fwData, Token(), Rulings(), Automatic: true,
            ParserPath: FakeParser.ExecutablePath, Cache: cache);
        var key = cache.TryKey(request)!;
        // Occupy the target path with a directory so File.Move(overwrite: true) fails.
        Directory.CreateDirectory(Path.Combine(cacheDir, key + ".json"));

        cache.Put(key, new ParsimonySummary(null, [], []));

        Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));
    }

    [Fact]
    public void SummaryCacheDetectsSameLengthInPlaceWriteWithinSameTimestamp()
    {
        var fwData = CreateProject(content: "<languageproject v='1' />");
        var fixedTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fwData, fixedTime);

        var cache = new ParsimonySummaryCache(Path.Combine(_root, "cache-mtime"), parserKey: _ => "parser-v1");
        var request = new ParsimonySummaryRequest(fwData, Token(), Rulings(), Automatic: true,
            ParserPath: FakeParser.ExecutablePath, Cache: cache);
        var firstKey = cache.TryKey(request);

        File.WriteAllText(fwData, "<languageproject v='2' />");
        File.SetLastWriteTimeUtc(fwData, fixedTime);
        var secondKey = cache.TryKey(request);

        Assert.NotNull(firstKey);
        Assert.NotNull(secondKey);
        Assert.NotEqual(firstKey, secondKey);
    }

    [Fact]
    public void SummaryCacheIgnoresDiskEntryWithNullChecks()
    {
        var fwData = CreateProject();
        var cacheDir = Path.Combine(_root, "cache-null-checks");
        var cache = new ParsimonySummaryCache(cacheDir, parserKey: _ => "parser-v1");
        var request = new ParsimonySummaryRequest(fwData, Token(), Rulings(), Automatic: true,
            ParserPath: FakeParser.ExecutablePath, Cache: cache);
        var key = cache.TryKey(request)!;
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, key + ".json"),
            $$$"""{"key":"{{{key}}}","summary":{"notCheckedReason":null,"checks":null,"unresolvedRulings":[]}}""");

        Assert.Null(cache.TryGet(key));
    }

    [Fact]
    public void RulingMetadataChangesInvalidateSummaryCacheKeyAndSameRulings()
    {
        var fwData = CreateProject();
        var cache = new ParsimonySummaryCache(Path.Combine(_root, "cache-meta"), parserKey: _ => "parser-v1");
        var judgment = new HumanJudgment("p", "j1", "r1", [], new RetractionJudgment());
        var revisionA = new HumanJudgmentRevisionProjection("rec-1", "j1", "r1", "cd1",
            "motif-human-judgment", 1, "retraction", "v", judgment, "head", "Title A", []);
        var revisionB = revisionA with { RecordTitle = "Title B" };
        var unavailA = new HumanJudgmentUnavailableProjection("rec-u", null, "bad", "pd1", "syntax", "ID-A", "U-A");
        var unavailTitle = unavailA with { RecordTitle = "U-B" };
        var unavailVisible = unavailA with { VisibleId = "ID-B" };

        var baseline = new HumanJudgmentLineageProjection("p", "Unavailable", "msg A", "s1", "d1",
            [revisionA], [], [unavailA]);
        var variants = new[]
        {
            baseline with { CapabilityMessage = "msg B" },
            baseline with { Revisions = [revisionB] },
            baseline with { Unavailable = [unavailTitle] },
            baseline with { Unavailable = [unavailVisible] },
        };

        var baseKey = cache.TryKey(new ParsimonySummaryRequest(fwData, Token(), baseline,
            Automatic: true, ParserPath: FakeParser.ExecutablePath, Cache: cache));
        Assert.NotNull(baseKey);
        Assert.True(TrialParsimonyRun.SameRulings(baseline, baseline));

        foreach (var variant in variants)
        {
            var variantKey = cache.TryKey(new ParsimonySummaryRequest(fwData, Token(), variant,
                Automatic: true, ParserPath: FakeParser.ExecutablePath, Cache: cache));
            Assert.NotEqual(baseKey, variantKey);
            Assert.False(TrialParsimonyRun.SameRulings(baseline, variant));
        }
    }

    [Fact]
    public void IsGrammarUnchangedDistinguishesNonGrammarAndGrammarEffects()
    {
        static DryRunModel DryRunWith(params string[] fields) => new(
            "sha256:" + new string('0', 64),
            "note",
            fields.Select(field => new ExpectedEffect(
                CanonicalId.FromGuid(Guid.NewGuid()), field,
                new Dictionary<string, string>(), new Dictionary<string, string>())).ToArray(),
            "sha256:" + new string('1', 64),
            new BoundDryRunAnchor("sha256:" + new string('0', 64), "sha256:" + new string('2', 64),
                "sha256:" + new string('1', 64), "1", "1", "1", "2026-01-01T00:00:00Z"));

        Assert.True(TrialJobHandler.IsGrammarUnchanged(DryRunWith(), cache: null, hasPrerequisites: false));
        Assert.True(TrialJobHandler.IsGrammarUnchanged(DryRunWith(
            ExpectedEffect.WarningField,
            "system/rnGenericRec/title",
            "system/rnGenericRec/description",
            "system/rnGenericRec/type",
            "system/rnGenericRec/motifJudgmentData",
            "system/rnResearchNbk/records"), cache: null, hasPrerequisites: false));
        Assert.False(TrialJobHandler.IsGrammarUnchanged(DryRunWith(), cache: null, hasPrerequisites: true));
        Assert.False(TrialJobHandler.IsGrammarUnchanged(
            DryRunWith("system/rnGenericRec/title"), cache: null, hasPrerequisites: true));
        Assert.False(TrialJobHandler.IsGrammarUnchanged(
            DryRunWith("lexical/sense/gloss"), cache: null, hasPrerequisites: false));
        Assert.False(TrialJobHandler.IsGrammarUnchanged(
            DryRunWith("system/rnGenericRec/title", "lexical/entry/allomorphs"), cache: null, hasPrerequisites: false));
        // Without a cache to verify ownership, StTxtPara edits stay conservative and rebuild facts.
        Assert.False(TrialJobHandler.IsGrammarUnchanged(
            DryRunWith("analysis/stTxtPara/contents"), cache: null, hasPrerequisites: false));
    }

    private static string MinimalGrammarHealthJson() => JsonSerializer.Serialize(new
    {
        schema = PanGlossInterfaceVersions.GrammarHealthSchemaId,
        schemaVersion = PanGlossInterfaceVersions.GrammarHealthSchemaVersion,
        locale = "en",
        fst_checked = false,
        fst_check_error = (string?)null,
        fieldworks_project = new { name = (string?)null, source = (string?)null },
        summary = Array.Empty<object>(),
        diagnostics = Array.Empty<object>(),
    });
}
