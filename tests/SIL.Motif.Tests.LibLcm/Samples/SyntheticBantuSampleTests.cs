using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Samples;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class SyntheticBantuSampleTests(ITestOutputHelper output)
{
    private const string SampleFolder = "synthetic-bantu";

    [Fact]
    public async Task SyntheticBantuVariantsValidateBuildAndReopen()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);

        try
        {
            var sampleFolder = SyntheticSampleInputs.SampleDirectory(RepositoryRoot(), SampleFolder);
            var specPath = Path.Combine(sampleFolder, "sample.json");
            var bugsPath = Path.Combine(sampleFolder, "bugs.json");
            using var schema = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(RepositoryRoot(), "samples", "sample.schema.json")));
            using var spec = JsonDocument.Parse(await File.ReadAllTextAsync(specPath));
            using var bugs = JsonDocument.Parse(await File.ReadAllTextAsync(bugsPath));
            SampleJsonSchemaValidator.AssertValid(spec.RootElement, schema.RootElement);
            SampleJsonSchemaValidator.AssertValid(bugs.RootElement,
                schema.RootElement.GetProperty("$defs").GetProperty("bugList"), schema.RootElement);

            var disclaimer = spec.RootElement.GetProperty("disclaimer").GetString()!;
            foreach (var bug in bugs.RootElement.EnumerateArray())
                Assert.Equal(disclaimer, bug.GetProperty("disclaimer").GetString());

            using var buildMatrix = await BuildMatrixAsync(root, specPath, bugsPath);
            var variants = buildMatrix.RootElement.GetProperty("variants").EnumerateArray()
                .ToDictionary(variant => variant.GetProperty("name").GetString()!,
                    variant => variant.GetProperty("build"), StringComparer.Ordinal);
            Assert.Equal(bugs.RootElement.GetArrayLength() + 1, variants.Count);

            Reopen(variants["fixed"].GetProperty("projectPath").GetString()!, disclaimer);

            foreach (var bug in bugs.RootElement.EnumerateArray())
            {
                var bugId = bug.GetProperty("id").GetString()!;
                var variant = variants[bugId];
                Assert.Equal([bugId], variant.GetProperty("appliedBugs").EnumerateArray()
                    .Select(appliedBug => appliedBug.GetString()!).ToArray());
                Reopen(variant.GetProperty("projectPath").GetString()!, disclaimer);
            }
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    internal async Task SyntheticBantuVariantsMatchDeclaredSymptomsAndPinParserWork()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);

        try
        {
            var sampleFolder = SyntheticSampleInputs.SampleDirectory(RepositoryRoot(), SampleFolder);
            var specPath = Path.Combine(sampleFolder, "sample.json");
            var bugsPath = Path.Combine(sampleFolder, "bugs.json");
            var expectedPath = Path.Combine(sampleFolder, "expected.json");
            using var spec = JsonDocument.Parse(await File.ReadAllTextAsync(specPath));
            using var bugs = JsonDocument.Parse(await File.ReadAllTextAsync(bugsPath));
            var definitions = bugs.RootElement.EnumerateArray().ToArray();
            var bugIds = definitions.Select(bug => bug.GetProperty("id").GetString()!).ToArray();
            var wordOccurrences = WordOccurrencesByText(spec.RootElement);
            var textCount = wordOccurrences.Values.Sum();
            var parserProbeWords = definitions
                .Where(bug => bug.GetProperty("symptom").GetProperty("kind").GetString() == "slow")
                .SelectMany(bug => bug.GetProperty("symptom").GetProperty("words").EnumerateArray())
                .Select(word => word.GetString()!)
                .ToHashSet(StringComparer.Ordinal);

            // Build fixed + single-bug variants in one process concurrently with the combined all-bugs build.
            var matrixTask = BuildMatrixAsync(root, specPath, bugsPath);
            var brokenBuildTask = BuildVariantAsync(root, specPath, bugsPath, bugIds, "all-bugs");
            try
            {
                await Task.WhenAll(matrixTask, brokenBuildTask);
            }
            catch
            {
                foreach (var task in new[] { matrixTask, brokenBuildTask })
                {
                    try { (await task).Dispose(); }
                    catch (Exception) { }
                }
                throw;
            }
            using var buildMatrix = await matrixTask;
            using var brokenBuild = await brokenBuildTask;
            var variants = buildMatrix.RootElement.GetProperty("variants").EnumerateArray()
                .ToDictionary(variant => variant.GetProperty("name").GetString()!,
                    variant => variant.GetProperty("build"), StringComparer.Ordinal);
            Assert.Equal(definitions.Length + 1, variants.Count);
            var fixedBuild = variants["fixed"];

            using var assessSlots = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount, 2, 4));
            async Task<AssessmentSnapshot> AssessBoundedAsync(
                JsonElement buildResult, IReadOnlySet<string>? assessmentWords = null, IReadOnlySet<string>? traceWords = null)
            {
                await assessSlots.WaitAsync();
                try
                {
                    return await AssessTextsAsync(root, buildResult, wordOccurrences, assessmentWords, traceWords);
                }
                finally
                {
                    assessSlots.Release();
                }
            }

            var fixedTask = AssessBoundedAsync(fixedBuild, traceWords: parserProbeWords);
            var variantTasks = definitions.ToDictionary(
                bug => bug.GetProperty("id").GetString()!,
                bug =>
                {
                    var bugId = bug.GetProperty("id").GetString()!;
                    var symptom = bug.GetProperty("symptom");
                    var expectedWords = symptom.GetProperty("words").EnumerateArray()
                        .Select(word => word.GetString()!).Order(StringComparer.Ordinal).ToArray();
                    var assessmentWords = expectedWords.ToHashSet(StringComparer.Ordinal);
                    var traceWords = symptom.GetProperty("kind").GetString() == "slow" ? assessmentWords : null;
                    return AssessBoundedAsync(variants[bugId], assessmentWords, traceWords);
                },
                StringComparer.Ordinal);
            var brokenTask = AssessBoundedAsync(brokenBuild.RootElement);
            await Task.WhenAll(variantTasks.Values.Append(fixedTask).Append(brokenTask));

            var fixedResult = await fixedTask;
            Assert.Equal(textCount, fixedResult.Words);
            Assert.True(fixedResult.Words == fixedResult.Parsed,
                $"Fixed sample has unparsed words: {string.Join(", ", fixedResult.Outcomes.Where(pair => pair.Value != "analysed").Select(pair => pair.Key))}");
            var fixedGrammar = ReadGrammarFindings(fixedBuild);
            Assert.DoesNotContain(fixedGrammar, finding => finding.Level == "error");

            var variantResults = new Dictionary<string, AssessmentSnapshot>(StringComparer.Ordinal)
            {
                ["fixed"] = fixedResult,
            };
            var variantFailures = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                ["fixed"] = new(StringComparer.Ordinal),
            };
            var declaredFailures = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var bug in definitions)
            {
                var bugId = bug.GetProperty("id").GetString()!;
                var symptom = bug.GetProperty("symptom");
                var expectedWords = symptom.GetProperty("words").EnumerateArray()
                    .Select(word => word.GetString()!).Order(StringComparer.Ordinal).ToArray();
                var result = await variantTasks[bugId];
                Assert.Equal(expectedWords, result.Outcomes.Keys.Order(StringComparer.Ordinal));
                variantResults.Add(bugId, result);
                var actualFailures = result.Outcomes.Where(pair => pair.Value != "analysed")
                    .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
                if (symptom.GetProperty("kind").GetString() == "slow")
                {
                    Assert.Empty(actualFailures);
                    variantFailures.Add(bugId, new(StringComparer.Ordinal));
                    Assert.All(expectedWords, word => Assert.Contains(word, result.Outcomes.Keys));
                    var brokenWork = result.Work.GetValueOrDefault();
                    var fixedWork = fixedResult.Work.GetValueOrDefault();
                    Assert.True(result.Work.HasValue && fixedResult.Work.HasValue,
                        "Both slow-variant measurements must trace their declared words.");
                    output.WriteLine(
                        $"slow variant work={brokenWork}; fixed work={fixedWork}; ratio={(double)brokenWork / fixedWork:F2}x");
                    Assert.True(brokenWork >= fixedWork * 10,
                        $"Slow bug '{bugId}' needs 10x parser work; fixed={fixedResult}, broken={result}.");
                }
                else
                {
                    Assert.True(expectedWords.SequenceEqual(actualFailures),
                        $"Bug '{bugId}' expected failures [{string.Join(", ", expectedWords)}], " +
                        $"got [{string.Join(", ", actualFailures)}].");
                    foreach (var word in expectedWords)
                        Assert.True(declaredFailures.TryAdd(word, bugId), $"Word '{word}' is assigned to two bugs.");
                    variantFailures.Add(bugId,
                        expectedWords.ToDictionary(word => word, _ => bugId, StringComparer.Ordinal));
                }
            }

            var brokenResult = await brokenTask;
            variantResults.Add("all-bugs", brokenResult);
            var combinedFailures = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var word in brokenResult.Outcomes.Where(pair => pair.Value != "analysed")
                         .Select(pair => pair.Key).Order(StringComparer.Ordinal))
            {
                Assert.True(declaredFailures.TryGetValue(word, out var bugId),
                    $"Combined variant failed undeclared word '{word}'.");
                combinedFailures.Add(word, bugId!);
            }
            variantFailures.Add("all-bugs", combinedFailures);

            var expected = new SampleExpected(
                spec.RootElement.GetProperty("disclaimer").GetString()!,
                ToExpected(fixedResult),
                ToExpected(brokenResult, combinedFailures),
                variantResults.ToDictionary(pair => pair.Key,
                    pair => ToExpected(pair.Value, variantFailures[pair.Key]),
                    StringComparer.Ordinal));
            var json = JsonSerializer.Serialize(expected, ExpectedJsonOptions);
            if (Environment.GetEnvironmentVariable("MOTIF_SAMPLES_UPDATE_EXPECTED") == "1")
                await File.WriteAllTextAsync(expectedPath, json + Environment.NewLine, new UTF8Encoding(false));
            else
            {
                var actual = JsonNode.Parse(json)!;
                var pinned = JsonNode.Parse(await File.ReadAllTextAsync(expectedPath))!;
                SampleParserWorkPins.ApplyBantu(pinned);
                RemoveWallClock(actual);
                RemoveWallClock(pinned);
                Assert.True(JsonNode.DeepEquals(pinned, actual),
                    "Pinned parser results changed; update expected.json intentionally.");
            }
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static async Task<JsonDocument> BuildMatrixAsync(string root, string specPath, string bugsPath)
    {
        var builder = Path.Combine(BuildOutput.ProductDirectory,
            HostPlatform.IsWindows ? "SIL.Motif.SampleProjects.exe" : "SIL.Motif.SampleProjects");
        var start = new ProcessStartInfo(builder) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("build-matrix");
        start.ArgumentList.Add(specPath);
        start.ArgumentList.Add(root);
        start.ArgumentList.Add("--bugs");
        start.ArgumentList.Add(bugsPath);
        var result = await RunAsync(start);
        Assert.True(result.ExitCode == 0, result.Error);
        return JsonDocument.Parse(result.Output);
    }

    private static async Task<JsonDocument> BuildVariantAsync(
        string root, string specPath, string bugsPath, string[] bugIds, string variant)
    {
        var builder = Path.Combine(BuildOutput.ProductDirectory,
            HostPlatform.IsWindows ? "SIL.Motif.SampleProjects.exe" : "SIL.Motif.SampleProjects");
        var start = new ProcessStartInfo(builder) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(specPath);
        start.ArgumentList.Add(Path.Combine(root, variant));
        start.ArgumentList.Add("--bugs");
        start.ArgumentList.Add(bugsPath);
        foreach (var bugId in bugIds)
        {
            start.ArgumentList.Add("--bug");
            start.ArgumentList.Add(bugId);
        }
        var result = await RunAsync(start);
        Assert.True(result.ExitCode == 0, result.Error);
        return JsonDocument.Parse(result.Output);
    }

    private static async Task<AssessmentSnapshot> AssessTextsAsync(
        string root, JsonElement buildResult, IReadOnlyDictionary<string, int> wordOccurrences,
        IReadOnlySet<string>? assessmentWords = null, IReadOnlySet<string>? traceWords = null)
    {
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        var wordWork = new Dictionary<string, long>(StringComparer.Ordinal);
        var tracedWords = traceWords is null ? null : new HashSet<string>(StringComparer.Ordinal);
        var words = 0;
        var parsed = 0;
        var work = 0L;
        var assessmentId = Guid.NewGuid().ToString("N")[..8];
        var workerRoot = Path.Combine(root, "w", assessmentId);
        var projectPath = buildResult.GetProperty("projectPath").GetString()!;
        var selection = assessmentWords is null
            ? new SelectionRequest(AllWordforms: false,
                TextIds: buildResult.GetProperty("texts").EnumerateArray()
                    .Select(text => Guid.Parse(text.GetProperty("guid").GetString()!)).ToArray(),
                Words: [], RetryFailed: false, RetryWorkOver: null)
            : new SelectionRequest(AllWordforms: false, TextIds: [],
                Words: assessmentWords.Order(StringComparer.Ordinal).ToArray(),
                RetryFailed: false, RetryWorkOver: null);
        var request = new AssessRequest(projectPath, selection, NoBackground: true);
        var stopwatch = Stopwatch.StartNew();
        // Run in-process so each variant avoids spawning and warming a separate CLI host.
        var assessment = await Task.Run(() =>
            AssessCommand.Assess(request, workerRoot, onProgress: null, CancellationToken.None));
        stopwatch.Stop();
        Assert.True(assessment.Succeeded, assessment.Refusal?.Message);

        using var invoker = traceWords is null ? null : new PanGlossInvoker();
        var tracer = invoker is null ? null : new PanGlossTracer(invoker);
        foreach (var item in assessment.Value!.Words)
        {
            var form = item.Word;
            var normalized = form.Normalize(NormalizationForm.FormC);
            var outcome = item.Outcome;
            var occurrenceCount = wordOccurrences.GetValueOrDefault(normalized);
            Assert.True(occurrenceCount > 0, $"Assessment returned undeclared sample word '{form}'.");
            words += occurrenceCount;
            if (outcomes.TryGetValue(normalized, out var previous))
                Assert.Equal(previous, outcome);
            else
                outcomes.Add(normalized, outcome);
            if (outcome == "analysed") parsed += occurrenceCount;

            if (tracer is null || !traceWords!.Contains(normalized) || !tracedWords!.Add(normalized)) continue;
            var trace = await tracer.TraceAsync(projectPath, form,
                CancellationToken.None, TimeSpan.FromSeconds(30));
            var completed = Assert.IsType<PanGlossTraceOutcome.Completed>(trace);
            var details = Assert.IsType<PanGlossTraceDetails>(completed.Details);
            var wordUnits = details.Categories.Sum(category => category.Work);
            work += wordUnits;
            wordWork[normalized] = wordUnits;
        }

        if (traceWords is not null)
            Assert.Equal(traceWords.Order(StringComparer.Ordinal), tracedWords!.Order(StringComparer.Ordinal));

        return new AssessmentSnapshot(outcomes, words, parsed,
            traceWords is null ? null : work, stopwatch.ElapsedMilliseconds,
            tracedWords?.Order(StringComparer.Ordinal).ToArray(), assessmentWords?.Order(StringComparer.Ordinal).ToArray(),
            wordWork);
    }

    private static Dictionary<string, int> WordOccurrencesByText(JsonElement sample)
    {
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var text in sample.GetProperty("texts").EnumerateArray())
        foreach (var form in text.GetProperty("sentences").EnumerateArray()
                     .SelectMany(sentence => sentence.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                     .Distinct(StringComparer.Ordinal))
        {
            var normalized = form.Normalize(NormalizationForm.FormC);
            occurrences[normalized] = occurrences.GetValueOrDefault(normalized) + 1;
        }
        return occurrences;
    }

    private static GrammarFindingExpected[] ReadGrammarFindings(JsonElement buildResult)
    {
        var projectPath = buildResult.GetProperty("projectPath").GetString()!;
        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(projectPath));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(outcome.Value!.HasBaseline, "Grammar check needs the Baseline captured by Assessment.");

        return outcome.Value.Findings
            .Select(finding =>
            {
                string? warningReason = null;
                if (finding.Severity == GrammarDiagnosticLevel.Warning)
                {
                    Assert.True(GrammarWarningReasons.TryGetValue(finding.Code!, out var reason),
                        $"Warning '{finding.Code}' needs a one-line reason.");
                    Assert.False(string.IsNullOrWhiteSpace(reason),
                        $"Warning '{finding.Code}' needs a one-line reason.");
                    Assert.DoesNotContain("\r", reason!);
                    Assert.DoesNotContain("\n", reason!);
                    warningReason = reason;
                }

                return new GrammarFindingExpected(
                    finding.Severity.ToWireValue(),
                    finding.Code ?? string.Empty,
                    finding.Group ?? string.Empty,
                    finding.Description,
                    finding.Guidance,
                    finding.Subject.Select(subject => subject.Text).Order(StringComparer.Ordinal).ToArray(),
                    warningReason);
            })
            .OrderBy(finding => finding.Code, StringComparer.Ordinal)
            .ThenBy(finding => finding.Level, StringComparer.Ordinal)
            .ThenBy(finding => finding.Description, StringComparer.Ordinal)
            .ToArray();
    }

    private static void Reopen(string projectPath, string disclaimer)
    {
        using var cache = new FwDataProjectLoader().LoadPrivateCache(projectPath);
        var description = cache.LangProject.Description.get_String(cache.DefaultAnalWs).Text;
        Assert.StartsWith(disclaimer, description, StringComparison.Ordinal);
    }

    private static SampleVariantExpected ToExpected(
        AssessmentSnapshot result, Dictionary<string, string>? failing = null) =>
        new(result.Words, result.Parsed, result.Words == 0 ? 0 : (double)result.Parsed / result.Words,
            result.Work, result.WallClockMs, result.SelectedWords,
            result.TracedWords is null ? null : SlowestWords(result), result.TracedWords,
            failing ?? new Dictionary<string, string>(StringComparer.Ordinal));

    private static string[] SlowestWords(AssessmentSnapshot result) => result.WordWork
        .OrderByDescending(pair => pair.Value)
        .ThenBy(pair => pair.Key, StringComparer.Ordinal)
        .Take(4)
        .Select(pair => pair.Key)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static void RemoveWallClock(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("wallClockMs");
            foreach (var value in obj.Select(pair => pair.Value).Where(value => value is not null))
                RemoveWallClock(value!);
        }
        else if (node is JsonArray array)
        {
            foreach (var value in array.Where(value => value is not null))
                RemoveWallClock(value!);
        }
    }

    private static async Task<CliProcessResult> RunAsync(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        return await TestChildren.RunAsync(start, TestChildren.CliDeadline);
    }

    private static string NewRoot() => Path.Combine(
        TestTempDirectory.RunRoot, "SB", Guid.NewGuid().ToString("N"));

    private static string RepositoryRoot() =>
        Path.GetFullPath(Path.Combine(BuildOutput.ProductDirectory, "..", ".."));

    private static void DeleteDirectory(string root)
    {
        if (Directory.Exists(root))
        {
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
        }
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record AssessmentSnapshot(
        Dictionary<string, string> Outcomes, int Words, int Parsed, long? Work, long WallClockMs,
        string[]? TracedWords, string[]? SelectedWords, Dictionary<string, long> WordWork);
    private sealed record SampleExpected(
        string Disclaimer, SampleVariantExpected Fixed, SampleVariantExpected Broken,
        Dictionary<string, SampleVariantExpected> Variants);
    private sealed record SampleVariantExpected(
        int Words, int Parsed, double TextCoverage, long? Work, long WallClockMs, string[]? SelectedWords,
        string[]? SlowestWords, string[]? TracedWords, Dictionary<string, string> Failing);
    private sealed record GrammarFindingExpected(
        string Level, string Code, string Group, string Description, string? Guidance,
        string[] Subjects, string? WarningReason);

    private static readonly JsonSerializerOptions ExpectedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private static readonly Dictionary<string, string> GrammarWarningReasons = new(StringComparer.Ordinal)
    {
        ["lexicon.duplicate-entry"] = "The sample deliberately carries entries that repeat a form and first gloss; the check only reports them.",
    };
}

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
[Trait("MotifTestLevel", "System")]
public sealed class RealParserSyntheticBantuSampleTests(ITestOutputHelper output)
{
    [RealParserFact]
    public Task SyntheticBantuVariantsMatchDeclaredSymptomsAndPinParserWork() =>
        new SyntheticBantuSampleTests(output).SyntheticBantuVariantsMatchDeclaredSymptomsAndPinParserWork();
}
