using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

public sealed class PhonologyExamplesInvocationTests : IClassFixture<PhonologyExamplesInvocationTests.SharedFixture>, IDisposable
{
    /// <summary>One copied fake parser, cached surface probe, and immutable grammar shared across tests.</summary>
    public sealed class SharedFixture : IDisposable
    {
        public string Root { get; } = MachineScope.UniqueScratch("motif-phonology-shared-");
        public string Executable { get; }
        public string Grammar { get; }
        public PanGlossInvoker Invoker { get; }

        public SharedFixture()
        {
            Directory.CreateDirectory(Root);
            Executable = CreatePhonologyFake(Path.Combine(Root, "parser café 空"));
            Grammar = CreateGrammar(Path.Combine(Root, "source café 空"));
            Invoker = new PanGlossInvoker(Executable);
        }

        public void ClearBehaviour()
        {
            var path = Path.Combine(Path.GetDirectoryName(Executable)!, "_phonology-behaviour.json");
            if (File.Exists(path)) File.Delete(path);
        }

        public void Dispose()
        {
            Invoker.Dispose();
            TryDelete(Root);
        }
    }

    private readonly SharedFixture _shared;
    private string? _testRoot;
    private static readonly PhonologyLimits Limits = new(1001, 5000);
    private static readonly PhonologyGenerationContext Context = new PhonologyGenerationContext.FwdataEntry(
        "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", PhonologyMsaClass.MoStemMsa);

    public PhonologyExamplesInvocationTests(SharedFixture shared)
    {
        _shared = shared;
        _shared.ClearBehaviour();
    }

    public void Dispose()
    {
        _shared.ClearBehaviour();
        if (_testRoot is not null) TryDelete(_testRoot);
    }

    private string TestRoot
    {
        get
        {
            if (_testRoot is null)
            {
                _testRoot = MachineScope.UniqueScratch("motif-phonology-");
                Directory.CreateDirectory(_testRoot);
            }
            return _testRoot;
        }
    }

    private static string CreatePhonologyFake(string directory)
    {
        var executable = FakeParser.CopyRecordingInvocations(directory);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(executable)!, "_fake-pangloss-phonology-v1"), string.Empty);
        return executable;
    }

    private static string CreateGrammar(string source)
    {
        Directory.CreateDirectory(source);
        var grammar = Path.Combine(source, "grammar café 空.fwdata");
        File.WriteAllText(grammar, "{\"surfaces\":{\"m+baya\":\"mbaya\",\"café\":\"café\"}}");
        Directory.CreateDirectory(Path.Combine(source, "WritingSystemStore"));
        File.WriteAllText(Path.Combine(source, "WritingSystemStore", "swh.ldml"), "<ldml/>");
        return grammar;
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string _executable => _shared.Executable;
    private string _grammar => _shared.Grammar;

    private string IsolatedExecutable(string name = "parser café 空") =>
        CreatePhonologyFake(Path.Combine(TestRoot, name));

    private string IsolatedGrammar(string name = "source café 空") =>
        CreateGrammar(Path.Combine(TestRoot, name));

    private PanGlossRequest.PhonologyExamples Request(IReadOnlyList<PhonologyExample>? examples = null, string? grammar = null) =>
        new(grammar ?? _grammar, examples ?? [new PhonologyExample("nasal", "m+baya", ["mbaya"], Context,
            new CitationView("Published grammar", "P2 §4"))], Limits);

    private void Configure(object settings, string? executable = null) => File.WriteAllText(
        Path.Combine(Path.GetDirectoryName(executable ?? _executable)!, "_phonology-behaviour.json"), JsonSerializer.Serialize(settings));

    private Task<PanGlossOutcome> Run(PanGlossRequest.PhonologyExamples? request = null) =>
        _shared.Invoker.RunAsync(request ?? Request(), "test:phonology", CancellationToken.None, TimeSpan.FromSeconds(30));

    private async Task<PanGlossOutcome> RunIsolated(string executable, PanGlossRequest.PhonologyExamples? request = null)
    {
        using var invoker = new PanGlossInvoker(executable);
        return await invoker.RunAsync(request ?? Request(), "test:phonology", CancellationToken.None, TimeSpan.FromSeconds(30));
    }

    private string Captured(string name, string? executable = null) =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(executable ?? _executable)!, "_phonology-" + name + ".json"));

    private static PhonologyMeasurement Measurement(PanGlossOutcome outcome)
    {
        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        return Assert.IsType<PhonologyMeasurement>(((PanGlossOutcome.Completed)outcome).Phonology);
    }

    [Fact]
    public async Task TypedInvocationBindsPrivateBytesAndPreservesFileIdentityAndCitationOnlyInAuthorInput()
    {
        var executable = IsolatedExecutable();
        var grammarBytes = File.ReadAllBytes(_grammar);
        var executableHash = PhonologyInvocationInputs.DigestFile(executable);
        var outcome = await RunIsolated(executable);
        var measurement = Measurement(outcome);
        var argv = JsonSerializer.Deserialize<string[]>(Captured("argv", executable))!;
        Assert.Equal(5, argv.Length);
        Assert.Equal("phonology-examples", argv[0]);
        Assert.NotEqual(_grammar, argv[1]);
        Assert.Equal(Path.GetFileName(_grammar), Path.GetFileName(argv[1]));
        Assert.Equal("inputs", Path.GetFileName(Path.GetDirectoryName(argv[1])));
        Assert.Equal("request.json", Path.GetFileName(argv[2]));
        Assert.Equal("--out", argv[3]);
        Assert.Equal("result.json", Path.GetFileName(argv[4]));
        Assert.False(Directory.Exists(Path.GetDirectoryName(argv[2])));
        var requestBytes = Encoding.UTF8.GetBytes(Captured("request", executable));
        using var request = JsonDocument.Parse(requestBytes);
        Assert.Equal(["schemaVersion", "limits", "examples"], request.RootElement.EnumerateObject().Select(p => p.Name));
        var example = request.RootElement.GetProperty("examples")[0];
        Assert.False(example.TryGetProperty("citation", out _));
        Assert.Equal("m+baya", example.GetProperty("underlying").GetString());
        Assert.Equal("mbaya", example.GetProperty("expected")[0].GetString());
        Assert.Equal(PhonologyInvocationInputs.Digest(grammarBytes), measurement.GrammarSha256);
        Assert.Equal(GrammarExportFormats.FwData, measurement.GrammarExportFormat);
        Assert.Equal(PhonologyInvocationInputs.Digest(requestBytes), measurement.RequestFileSha256);
        Assert.Equal(executableHash, measurement.ExecutableSha256);
        Assert.Equal(PhonologyInvocationInputs.Digest(Encoding.UTF8.GetBytes(Captured("result", executable))), measurement.OutputSha256);
        Assert.Equal("fake-phonology/v1", measurement.ProducerBuild);
        Assert.Equal(new string('a', 64), measurement.ProducerRequestSha256);
        var dependency = Assert.Single(measurement.GrammarDependencies);
        Assert.Equal("WritingSystemStore/swh.ldml", dependency.Path);
        Assert.Equal(PhonologyInvocationInputs.Digest(Encoding.UTF8.GetBytes("<ldml/>")), dependency.Sha256);
        Assert.Equal(grammarBytes, File.ReadAllBytes(_grammar));
        Assert.Equal(["describe", "phonology-examples"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task OriginalChangesAfterStagingDoNotRebindProducerEvidence()
    {
        var grammar = IsolatedGrammar();
        var before = PhonologyInvocationInputs.DigestFile(grammar);
        Configure(new { mode = "mutateOriginal", originalPath = grammar });
        var measurement = Measurement(await Run(Request(grammar: grammar)));
        Assert.Equal(before, measurement.GrammarSha256);
        Assert.NotEqual(before, PhonologyInvocationInputs.DigestFile(grammar));
    }

    [Fact]
    public async Task ConcurrentInvocationsOfOneRequestHaveIndependentFrozenInputs()
    {
        var firstExecutable = IsolatedExecutable();
        var other = IsolatedExecutable("other parser");
        var expected = new List<string> { "mbaya" };
        var request = Request([new PhonologyExample("shared", "m+baya", expected, Context)]);
        using var first = new PanGlossInvoker(firstExecutable);
        using var second = new PanGlossInvoker(other);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var firstRun = first.RunAsync(request, "first", timeout.Token);
        var secondRun = second.RunAsync(request, "second", timeout.Token);
        expected[0] = "changed";
        var results = await Task.WhenAll(firstRun, secondRun);
        Assert.All(results, result => Assert.Equal(["mbaya"], Assert.Single(Measurement(result).Rows).Expected));
        var firstArgs = JsonSerializer.Deserialize<string[]>(Captured("argv", firstExecutable))!;
        var secondArgs = JsonSerializer.Deserialize<string[]>(Captured("argv", other))!;
        Assert.NotEqual(firstArgs[1], secondArgs[1]);
        Assert.NotEqual(firstArgs[2], secondArgs[2]);
        Assert.NotEqual(firstArgs[4], secondArgs[4]);
    }

    [Fact]
    public async Task HcContextAndUppercaseFwdataKeepTheirExactSupportedWireShapes()
    {
        var grammar = IsolatedGrammar();
        var hc = new PhonologyGenerationContext.HcXmlEntry("entry 空");
        var hcGrammar = Path.ChangeExtension(grammar, ".xml");
        File.Copy(grammar, hcGrammar);
        var request = Request([new PhonologyExample("hc", "m+baya", ["mbaya"], hc)], grammar: hcGrammar);
        var measurement = Measurement(await Run(request));
        Assert.Empty(measurement.GrammarDependencies);
        Assert.Equal(hc, Assert.Single(measurement.Rows).ResolvedContext);
        var upper = Path.Combine(Path.GetDirectoryName(grammar)!, "Upper.FWDATA");
        File.Copy(grammar, upper);
        Assert.Single(Measurement(await Run(Request(grammar: upper))).GrammarDependencies);
    }

    [Fact]
    public async Task EveryExpectationMustBeObservedForAgreement()
    {
        var measurement = Measurement(await Run(Request([new PhonologyExample("two", "m+baya", ["mbaya", "other"], Context)])));
        var row = Assert.Single(measurement.Rows);
        Assert.Equal(PhonologyCompletion.Complete, row.Completion);
        Assert.Equal(PhonologyDisposition.Disagree, row.Disposition);
        Assert.Equal([true, false], row.ExpectedObserved);
        Assert.Equal("mbaya", row.Observed);
    }

    [Fact]
    public async Task IncompleteRowsRemainUnavailableEvenWithObservedExpectations()
    {
        Configure(new { mode = "incompleteTrueFlags" });
        var row = Assert.Single(Measurement(await Run()).Rows);
        Assert.Equal([true], row.ExpectedObserved);
        Assert.Equal("mbaya", row.Observed);
        Assert.Equal(PhonologyDisposition.Unavailable, row.Disposition);
        Assert.Equal(PhonologyCompletion.Incomplete, row.Completion);
        Assert.Equal(PhonologyReason.WorkCap, row.Reason);
        Assert.True(row.Capped);
    }

    [Fact]
    public async Task DeclaredVisitedAndAppliedListsAndMeasuredContextCountRemainDistinct()
    {
        var measurement = Measurement(await Run());
        Assert.Equal(7UL, measurement.MeasuredEntryCount);
        var row = Assert.Single(measurement.Rows);
        Assert.Equal(["first", "unused"], row.OrderedRuleIds);
        Assert.Equal(["first"], row.VisitedRuleIds);
        Assert.Equal(["first"], row.AppliedRuleIds);
        Assert.Equal(3UL, row.ParserWork);
        Assert.Equal(Context, row.ResolvedContext);
    }

    [Fact]
    public async Task ProducerNfdObservationDoesNotRewriteAuthoredStrings()
    {
        var row = Assert.Single(Measurement(await Run(Request([new PhonologyExample("unicode", "café", ["café"], Context)]))).Rows);
        Assert.Equal("café", row.Underlying);
        Assert.Equal(["café"], row.Expected);
        Assert.Equal("cafe\u0301", row.Observed);
        Assert.Equal(PhonologyDisposition.Agree, row.Disposition);
    }

    [Fact]
    public async Task ProducerFlagsCannotContradictDispositionOrCompletion()
    {
        foreach (var set in new[]
        {
            new Dictionary<string, object?> { ["rows/0/expectedObserved/0"] = false },
            new Dictionary<string, object?> { ["rows/0/capped"] = true },
            new Dictionary<string, object?> { ["rows/0/timedOut"] = true },
            new Dictionary<string, object?> { ["rows/0/completion"] = "incomplete", ["rows/0/reason"] = "stepCap" },
            new Dictionary<string, object?> { ["rows/0/completion"] = "notStarted", ["rows/0/reason"] = "invalidShape" },
            new Dictionary<string, object?> { ["rows/0/requestedContext"] = new { kind = "fwdataEntry", entryGuid = "entry", msaClass = "MoStemMsa" } }
        })
        {
            Configure(new { set });
            Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
        }
    }

    [Fact]
    public async Task DependenciesUseProducerUtf8FilenameOrderAndExcludeUncopiedFiles()
    {
        var grammar = IsolatedGrammar();
        var store = Path.Combine(Path.GetDirectoryName(grammar)!, "WritingSystemStore");
        File.WriteAllText(Path.Combine(store, "𐀀.ldml"), "supplementary");
        File.WriteAllText(Path.Combine(store, ".ldml"), "private-use");
        File.WriteAllText(Path.Combine(store, "ignored.LDML"), "ignored");
        var measurement = Measurement(await Run(Request(grammar: grammar)));
        Assert.Equal(["WritingSystemStore/swh.ldml", "WritingSystemStore/.ldml", "WritingSystemStore/𐀀.ldml"],
            measurement.GrammarDependencies.Select(d => d.Path));
    }

    [Fact]
    public async Task BalancedRemaindersAndOneDecreasingDeadlineAreValidated()
    {
        var examples = Enumerable.Range(0, 3).Select(i => new PhonologyExample("row" + i, "m+baya", ["mbaya"], Context)).ToArray();
        var rows = Measurement(await Run(Request(examples))).Rows;
        Assert.Equal([334UL, 334UL, 333UL], rows.Select(r => r.EffectiveLimits.WorkCap));
        Assert.Equal([5000U, 4999U, 4998U], rows.Select(r => r.EffectiveLimits.TimeoutMs));
        Assert.Equal(PanGlossInvoker.DefaultWallClockCap + TimeSpan.FromMilliseconds(Limits.TimeoutMs),
            PanGlossInvoker.ResolveWallClockCap(Request(examples), null));
        Configure(new { mode = "zeroTimeout" });
        Assert.All(Measurement(await Run(Request(examples))).Rows, r =>
        {
            Assert.Equal(0U, r.EffectiveLimits.TimeoutMs);
            Assert.Equal(PhonologyReason.Timeout, r.Reason);
            Assert.Equal(PhonologyDisposition.Unavailable, r.Disposition);
        });
    }

    [Theory]
    [InlineData("grammarSha256", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("requestFileSha256", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("grammarDependencies/0/sha256", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("grammarDependencies/0/path", "WritingSystemStore/other.ldml")]
    [InlineData("requestSha256", "SHA256:bad")]
    [InlineData("build", "")]
    [InlineData("rows/0/id", "another")]
    [InlineData("rows/0/underlying", "other")]
    [InlineData("rows/0/expected/0", "other")]
    [InlineData("rows/0/requestedContext/msaGuid", "another")]
    [InlineData("rows/0/resolvedContext/entryGuid", "another")]
    [InlineData("rows/0/requestedContext/kind", "unknown")]
    [InlineData("rows/0/requestedContext/msaClass", "MoInflAffMsa")]
    [InlineData("rows/0/disposition", "unavailable")]
    [InlineData("rows/0/completion", "unknown")]
    [InlineData("rows/0/reason", "unknown")]
    [InlineData("rows/0/reason", "timeout")]
    [InlineData("limits/scope", "parse")]
    [InlineData("limits/timeAllocation", "perRow")]
    [InlineData("rows/0/unknown", "value")]
    [InlineData("rows/0/requestedContext/unknown", "value")]
    [InlineData("unknown", "value")]
    public async Task WrongBindingsAndUnknownWireValuesNeverPublishEvidence(string path, string value)
    {
        Configure(new { set = new Dictionary<string, object?> { [path] = value } });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
    }

    [Theory]
    [InlineData("schemaVersion", 1)]
    [InlineData("limits/workCap", 1002)]
    [InlineData("limits/timeoutMs", 5001)]
    [InlineData("rows/0/effectiveLimits/workCap", 1002)]
    [InlineData("rows/0/effectiveLimits/timeoutMs", 5001)]
    [InlineData("rows/0/workSteps", 1002)]
    [InlineData("counts/agree", 2)]
    [InlineData("counts/total", 2)]
    [InlineData("completionCounts/complete", 2)]
    [InlineData("measuredEntryCount", 0)]
    public async Task WrongCountsLimitsAndCountersNeverPublishEvidence(string path, int value)
    {
        Configure(new { set = new Dictionary<string, object?> { [path] = value } });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
    }

    [Theory]
    [InlineData("id")]
    [InlineData("requestedContext")]
    [InlineData("resolvedContext")]
    [InlineData("observed")]
    [InlineData("reason")]
    [InlineData("effectiveLimits")]
    [InlineData("expectedObserved")]
    [InlineData("appliedRuleIds")]
    [InlineData("timedOut")]
    public async Task MissingRequiredFieldsIncludingNullableFactsAreRejected(string field)
    {
        Configure(new { remove = new[] { field } });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
    }

    [Theory]
    [InlineData("noResult")]
    [InlineData("oversized")]
    [InlineData("malformed")]
    [InlineData("duplicate")]
    [InlineData("mutateGrammar")]
    [InlineData("mutateDependency")]
    [InlineData("mutateRequest")]
    public async Task MissingMalformedOrChangedEvidenceIsIncomplete(string mode)
    {
        Configure(new { mode });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
    }

    [Theory]
    [InlineData("build")]
    [InlineData("grammarDependencies")]
    [InlineData("rows/0/requestedContext")]
    [InlineData("rows/0/resolvedContext")]
    [InlineData("rows/0/expected")]
    [InlineData("rows/0/expectedObserved")]
    [InlineData("rows/0/effectiveLimits")]
    [InlineData("rows/0/orderedRuleIds")]
    [InlineData("counts")]
    [InlineData("completionCounts")]
    public async Task NullRequiredValuesCannotBecomeCompletedEvidence(string field)
    {
        Configure(new { set = new Dictionary<string, object?> { [field] = null } });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
    }

    [Fact]
    public async Task MissingDuplicateOrReorderedRowsAreRejected()
    {
        foreach (var rows in new object[] { Array.Empty<object>(), new object[] { null! } })
        {
            Configure(new { set = new Dictionary<string, object?> { ["rows"] = rows } });
            Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
        }
        var examples = new[] { new PhonologyExample("first", "m+baya", ["mbaya"], Context),
            new PhonologyExample("second", "m+baya", ["mbaya"], Context) };
        Configure(new { set = new Dictionary<string, object?> { ["rows/1/id"] = "first" } });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run(Request(examples)));
        Configure(new { set = new Dictionary<string, object?> { ["rows/0/id"] = "second", ["rows/1/id"] = "first" } });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run(Request(examples)));
    }

    [Fact]
    public async Task RuleAndObservedBoundsAreEnforced()
    {
        foreach (var set in new[]
        {
            new Dictionary<string, object?> { ["rows/0/orderedRuleIds"] = Enumerable.Repeat("rule", 1025).ToArray() },
            new Dictionary<string, object?> { ["rows/0/appliedRuleIds/0"] = new string('r', 257) },
            new Dictionary<string, object?> { ["rows/0/observed"] = string.Concat(Enumerable.Repeat("🙂", 513)) },
            new Dictionary<string, object?> { ["rows/0/expectedObserved"] = Array.Empty<bool>() }
        })
        {
            Configure(new { set });
            Assert.IsType<PanGlossOutcome.Incomplete>(await Run());
        }
        var examples = Enumerable.Range(0, 2).Select(i => new PhonologyExample("row" + i, "m+baya", ["mbaya"], Context)).ToArray();
        var aggregate = new Dictionary<string, object?>();
        foreach (var row in new[] { "0", "1" })
            foreach (var list in new[] { "orderedRuleIds", "visitedRuleIds", "appliedRuleIds" })
                aggregate[$"rows/{row}/{list}"] = Enumerable.Repeat("rule", 1024).ToArray();
        Configure(new { set = aggregate });
        Assert.IsType<PanGlossOutcome.Incomplete>(await Run(Request(examples)));
    }

    [Fact]
    public async Task MissingProducerAndOldCapabilityPreserveOrdinaryRequests()
    {
        var executable = IsolatedExecutable();
        using var absent = new PanGlossInvoker(null);
        Assert.IsType<PanGlossOutcome.Unavailable>(await absent.RunAsync(Request(), "absent", CancellationToken.None));
        FakeParser.OmitDescribeEntries(executable, "phonology-examples");
        using var invoker = new PanGlossInvoker(executable);
        Assert.IsType<PanGlossOutcome.Unavailable>(await invoker.RunAsync(Request(), "old", CancellationToken.None));
        var batch = await invoker.RunAsync(new PanGlossRequest.Batch(_grammar, ["motifa"], TimeSpan.FromSeconds(1)), "ordinary", CancellationToken.None);
        Assert.True(batch is PanGlossOutcome.Completed, batch.Message);
        Assert.Equal(["describe", "batch"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task PhonologyCancellationAndTimeoutUseSharedContainment()
    {
        var started = Path.Combine(TestRoot, "started");
        Configure(new { mode = "hang", startedPath = started });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = _shared.Invoker.RunAsync(Request(), "cancel", cancellation.Token);
        await Wait.ForAsync(() => File.Exists(started) || pending.IsCompleted, TimeSpan.FromSeconds(20));
        Assert.True(File.Exists(started), "The contained producer did not start.");
        cancellation.Cancel();
        var cancelled = await Wait.Bound(pending, "the cancelled phonology run to finish", TimeSpan.FromSeconds(20));
        Assert.IsType<PanGlossOutcome.Cancelled>(cancelled);
        Assert.NotNull(cancelled.Containment);
        Assert.IsType<PanGlossOutcome.TimedOut>(await _shared.Invoker.RunAsync(Request(), "timeout", CancellationToken.None, TimeSpan.FromSeconds(1)));
    }

    [RequiresNonWindowsFact]
    public async Task ChangedExecutableBytesAreRefused()
    {
        var executable = IsolatedExecutable();
        Configure(new { mode = "changeExecutable" }, executable);
        var outcome = await RunIsolated(executable);
        Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
        Assert.Contains("executable changed", outcome.Message);
    }

    [Fact]
    public void GenuineProducerFixturesRetainExactRawBindingsAndCounterfactualFacts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var fixtures = Path.Combine(directory.FullName, "tests", "SIL.Motif.Tests.Commands", "PanGloss", "Fixtures", "Phonology");
        var bindings = JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, "bindings.json")))!.AsArray();
        foreach (var binding in bindings)
        {
            var name = binding!["name"]!.GetValue<string>();
            var bytes = File.ReadAllBytes(Path.Combine(fixtures, name + ".json"));
            Assert.Equal(binding["sha256"]!.GetValue<string>(), PhonologyInvocationInputs.Digest(bytes));
            Assert.Equal(binding["bytes"]!.GetValue<int>(), bytes.Length);
            var requestBytes = File.ReadAllBytes(Path.Combine(fixtures,
                name == "capped-result" ? "capped-request.json" : "request.json"));
            Assert.Equal(binding["requestFileSha256"]!.GetValue<string>(), PhonologyInvocationInputs.Digest(requestBytes));
            using var authored = JsonDocument.Parse(requestBytes);
            var examples = authored.RootElement.GetProperty("examples").Deserialize<PhonologyExample[]>(PhonologyJson.CreateOptions())!;
            var limits = authored.RootElement.GetProperty("limits").Deserialize<PhonologyLimits>(PhonologyJson.CreateOptions())!;
            var dependencies = binding["grammarDependencies"]!.AsArray().Select(d => new PhonologyGrammarDependency(
                d!["path"]!.GetValue<string>(), d["sha256"]!.GetValue<string>())).ToArray();
            var inputs = new PhonologyInvocationInputs("unused", binding["grammarSha256"]!.GetValue<string>(),
                Array.AsReadOnly(dependencies), "unused", binding["requestFileSha256"]!.GetValue<string>(), new string('e', 64));
            var measurement = PhonologyExamplesReader.Read(bytes, examples, limits, inputs);
            Assert.Equal(binding["build"]!.GetValue<string>(), measurement.ProducerBuild);
            Assert.Equal(binding["producerRequestSha256"]!.GetValue<string>(), measurement.ProducerRequestSha256);
            Assert.Equal(binding["counts"]!["agree"]!.GetValue<int>(), measurement.Rows.Count(r => r.Disposition == PhonologyDisposition.Agree));
            Assert.Equal(binding["counts"]!["disagree"]!.GetValue<int>(), measurement.Rows.Count(r => r.Disposition == PhonologyDisposition.Disagree));
            Assert.Equal(binding["counts"]!["unavailable"]!.GetValue<int>(), measurement.Rows.Count(r => r.Disposition == PhonologyDisposition.Unavailable));
            Assert.Equal(binding["completionCounts"]!["complete"]!.GetValue<int>(), measurement.Rows.Count(r => r.Completion == PhonologyCompletion.Complete));
            Assert.Equal(binding["completionCounts"]!["incomplete"]!.GetValue<int>(), measurement.Rows.Count(r => r.Completion == PhonologyCompletion.Incomplete));
            Assert.Equal(binding["completionCounts"]!["notStarted"]!.GetValue<int>(), measurement.Rows.Count(r => r.Completion == PhonologyCompletion.NotStarted));
            if (name == "empty-lexicon-result") Assert.Equal(0UL, measurement.MeasuredEntryCount);
            else Assert.Equal(10UL, measurement.MeasuredEntryCount);
        }
    }

    [Fact]
    public void TypedInputsAreBoundedAndCopiedWithoutNormalization()
    {
        var expected = new List<string> { "café" };
        var examples = new List<PhonologyExample> { new("unicode", "café", expected, Context) };
        var frozen = PhonologyInvocationInputs.Freeze(Request(examples));
        expected[0] = "changed"; examples.Clear();
        Assert.Equal(["café"], Assert.Single(frozen.Examples).Expected);
        foreach (var limits in new[] { new PhonologyLimits(0, 1), new(5_000_000_001, 1), new(1, 600_001) })
            Assert.Throws<ArgumentOutOfRangeException>(() => PhonologyInvocationInputs.Freeze(Request() with { Limits = limits }));
        foreach (var example in new[] { new PhonologyExample(new string('i', 129), "m+baya", ["mbaya"], Context),
            new("row", new string('x', 257), ["mbaya"], Context), new("row", "x", Enumerable.Repeat("x", 17).ToArray(), Context),
            new("row", "\uD800", ["mbaya"], Context) })
            Assert.Throws<ArgumentException>(() => PhonologyInvocationInputs.Freeze(Request([example])));
        Assert.Throws<ArgumentException>(() => PhonologyInvocationInputs.Freeze(Request([])));
        Assert.Throws<ArgumentException>(() => PhonologyInvocationInputs.Freeze(Request(Enumerable.Repeat(Request().Examples[0], 501).ToArray())));
        Assert.Throws<ArgumentException>(() => PhonologyInvocationInputs.Freeze(Request([Request().Examples[0], Request().Examples[0]])));
    }
}
