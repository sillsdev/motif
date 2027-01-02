using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Checks safety-net selection and refusal reporting when partial Before reuse skips a run or word.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class BeforeReuseRefusalTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Quick = "quick-word";
    private const string Extra = "extra-word";
    private const string Slow = "slow-word";
    private readonly IDisposable? _pinned = FakeParser.WhenNonePinned();
    private readonly string _root = MachineScope.UniqueScratch("motif-before-reuse-refusal-");

    [Fact]
    public void AdoptEarlierSafetyNetPrefersLongerSameBaselineRunAndBreaksTiesWithBoundRun()
    {
        var (path, managed, parser, boundId, standaloneId) = SeedBoundAndStandalone(
            boundTimeoutMs: 5_000, standaloneTimeoutMs: 6_000);
        using var database = ProjectMotifDatabase.Open(path);
        var token = CurrentToken(path);

        var adopted = BeforeAssessmentReuse.AdoptEarlierSafetyNet(
            database, token, new TrialLimits(TimeSpan.FromMilliseconds(3_000), ParserWorkLimit.Default), parser);

        Assert.Equal(TimeSpan.FromMilliseconds(6_000), adopted.Limits.PerWordLimit);
        Assert.NotNull(adopted.Detail);
        Assert.Contains(standaloneId, adopted.Detail, StringComparison.Ordinal);

        // Under the adopted 6_000 ms net, both complete words are reused and only the timed-out word is parsed again.
        var reused = TrialBaselines.Assess(path, [Quick, Extra, Slow], managed, parser, CancellationToken.None,
            adopted.Limits);
        Assert.True(reused.Succeeded, reused.Refusal?.Message);
        Assert.Equal(2, reused.Value!.ParseReuse!.ReusedWords);
        Assert.Equal(1, reused.Value.ParseReuse.ParsedWords);
        Assert.NotNull(reused.Value.ParseReuse.Refusal);
        Assert.Contains(standaloneId, reused.Value.ParseReuse.Refusal, StringComparison.Ordinal);
        Assert.True(BeforeAssessmentReuse.RefusesAKeptRun(reused.Value.ParseReuse.Refusal));

        // When both runs share the same limit, the Apply-bound run still wins the tie.
        SetTimeoutMs(database, boundId, 6_000);
        var tied = BeforeAssessmentReuse.AdoptEarlierSafetyNet(
            database, token, new TrialLimits(TimeSpan.FromMilliseconds(3_000), ParserWorkLimit.Default), parser);
        Assert.Equal(TimeSpan.FromMilliseconds(6_000), tied.Limits.PerWordLimit);
        Assert.Contains("Apply-bound", tied.Detail, StringComparison.Ordinal);
        Assert.Contains(boundId, tied.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void PartialReuseServesFittingWordAndReportsRefusalForStoppedWordWhenLimitShortens()
    {
        var (path, managed, parser, _, standaloneId) = SeedBoundAndStandalone(
            boundTimeoutMs: 2_000, standaloneTimeoutMs: 3_000);

        // The 2_000 ms limit serves quick (bound) and Extra (5 ms <= 2_000 ms) and parses only Slow again.
        var result = TrialBaselines.Assess(path, [Quick, Extra, Slow], managed, parser, CancellationToken.None,
            new TrialLimits(TimeSpan.FromMilliseconds(2_000), ParserWorkLimit.Default));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(2, result.Value!.ParseReuse!.ReusedWords);
        Assert.Equal(1, result.Value.ParseReuse.ParsedWords);
        Assert.NotNull(result.Value.ParseReuse.Refusal);
        Assert.Contains("1 stored word", result.Value.ParseReuse.Refusal, StringComparison.Ordinal);
        Assert.Contains(standaloneId, result.Value.ParseReuse.Refusal, StringComparison.Ordinal);
        Assert.True(BeforeAssessmentReuse.RefusesAKeptRun(result.Value.ParseReuse.Refusal));
    }

    [Fact]
    public void LargerStoredLimitReusesOnlyWordsThatFinishedWithinPresentLimit()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        scratch.Dispose();
        Directory.CreateDirectory(_root);
        var parser = FakeParser.Copy(Path.Combine(_root, "parser-word-by-word"));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        var managed = Path.Combine(_root, "managed-word-by-word");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), managed).Succeeded);

        const string tooSlow = "too-slow-word";
        const string untimed = "untimed-word";
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = Quick, outcome = "complete", elapsedMs = 5, parserWork = 10 },
                new { word = tooSlow, outcome = "complete", elapsedMs = 2_500, parserWork = 20 },
                new { word = Slow, outcome = "timed-out", elapsedMs = 3_000, parserWork = 30 },
                new { word = untimed, outcome = "complete", elapsedMs = 5, parserWork = 40 },
            },
        });

        var first = TrialBaselines.Assess(path, [Quick, tooSlow, Slow, untimed], managed, parser, CancellationToken.None,
            new TrialLimits(TimeSpan.FromMilliseconds(3_000), ParserWorkLimit.Default));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var firstCoverage = first.Value!.Measurements.Single(m => m.Kind == AssessmentKinds.Coverage).AssessmentId;
        var firstCorrectness = first.Value.Measurements.Single(m => m.Kind == AssessmentKinds.Correctness).AssessmentId;

        // Clear the recorded time on untimed in the stored word layer so it must be parsed again under a shorter limit.
        using (var database = ProjectMotifDatabase.Open(path))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                UPDATE WordResults SET ElapsedMs = NULL
                WHERE Word = $word AND LayerId IN (
                    SELECT LayerId FROM Assessments WHERE AssessmentId IN ($cov, $cor));
                """;
            command.Parameters.AddWithValue("$word", untimed);
            command.Parameters.AddWithValue("$cov", firstCoverage);
            command.Parameters.AddWithValue("$cor", firstCorrectness);
            Assert.True(command.ExecuteNonQuery() > 0);
        }

        var dispatched = new List<string>();
        var underShorter = TrialBaselines.Assess(path, [Quick, tooSlow, Slow, untimed], managed, parser,
            CancellationToken.None, new TrialLimits(TimeSpan.FromMilliseconds(1_000), ParserWorkLimit.Default),
            onDispatched: (words, _) => dispatched.AddRange(words));

        Assert.True(underShorter.Succeeded, underShorter.Refusal?.Message);
        Assert.Equal(1, underShorter.Value!.ParseReuse!.ReusedWords);
        Assert.Equal(3, underShorter.Value.ParseReuse.ParsedWords);
        Assert.Equal([Slow, tooSlow, untimed], dispatched.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void PartialReuseAcrossBacklogChangeReusesValidWordsAndLeavesRefusalNullWhenOnlyNewWordsAreParsed()
    {
        var (path, managed, parser, _, _) = SeedBoundAndStandalone(
            boundTimeoutMs: 5_000, standaloneTimeoutMs: 5_000);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var backlog = new BacklogRepository(database);
            backlog.Add(new BacklogRepository.NewItem(
                "backlog-only change", null, null, null, [], null, null, false, null, null, "tester", null));
        }

        // Only complete words asked plus one brand-new word: no candidate is refused, so Refusal stays null.
        var result = TrialBaselines.Assess(path, [Quick, Extra, "brand-new"], managed, parser, CancellationToken.None,
            new TrialLimits(TimeSpan.FromMilliseconds(5_000), ParserWorkLimit.Default));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(new ParseReuseReport(2, 1, null), result.Value!.ParseReuse);
    }

    [Fact]
    public void PartialReuseAcrossBacklogChangeReusesCompletedWordsAndReportsSkippedIncompleteWord()
    {
        var (path, managed, parser, _, standaloneId) = SeedBoundAndStandalone(
            boundTimeoutMs: 5_000, standaloneTimeoutMs: 5_000);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var backlog = new BacklogRepository(database);
            backlog.Add(new BacklogRepository.NewItem(
                "backlog-only change", null, null, null, [], null, null, false, null, null, "tester", null));
        }

        var result = TrialBaselines.Assess(path, [Quick, Extra, Slow], managed, parser, CancellationToken.None,
            new TrialLimits(TimeSpan.FromMilliseconds(5_000), ParserWorkLimit.Default));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(2, result.Value!.ParseReuse!.ReusedWords);
        Assert.Equal(1, result.Value.ParseReuse.ParsedWords);
        Assert.NotNull(result.Value.ParseReuse.Refusal);
        Assert.Contains("1 stored word", result.Value.ParseReuse.Refusal, StringComparison.Ordinal);
        Assert.Contains(standaloneId, result.Value.ParseReuse.Refusal, StringComparison.Ordinal);
        Assert.True(BeforeAssessmentReuse.RefusesAKeptRun(result.Value.ParseReuse.Refusal));
    }

    private (string Path, string Managed, string Parser, string BoundId, string StandaloneId) SeedBoundAndStandalone(
        int boundTimeoutMs, int standaloneTimeoutMs)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        scratch.Dispose();
        Directory.CreateDirectory(_root);
        var parser = FakeParser.Copy(Path.Combine(_root, "parser"));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        var managed = Path.Combine(_root, "managed");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), managed).Succeeded);
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = Quick, outcome = "complete", elapsedMs = 5, parserWork = 10 },
                new { word = Extra, outcome = "complete", elapsedMs = 5, parserWork = 10 },
                new { word = Slow, outcome = "timed-out", elapsedMs = standaloneTimeoutMs, parserWork = 20 },
            },
        });

        var first = TrialBaselines.Assess(path, [Quick], managed, parser, CancellationToken.None,
            new TrialLimits(TimeSpan.FromMilliseconds(boundTimeoutMs), ParserWorkLimit.Default));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var boundId = first.Value!.Measurements.Single(m => m.Kind == AssessmentKinds.Coverage).AssessmentId;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            new BeforeAssessmentBindingRepository(database).BindAll(
                [.. first.Value.AssessmentIds], CurrentToken(path).SemanticIdentity);
        }

        var second = TrialBaselines.Assess(path, [Extra, Slow], managed, parser, CancellationToken.None,
            new TrialLimits(TimeSpan.FromMilliseconds(standaloneTimeoutMs), ParserWorkLimit.Default));
        Assert.True(second.Succeeded, second.Refusal?.Message);
        var standaloneId = second.Value!.Measurements.Single(m => m.Kind == AssessmentKinds.Coverage).AssessmentId;
        return (path, managed, parser, boundId, standaloneId);
    }

    private static void SetTimeoutMs(MotifDatabase database, string assessmentId, int timeoutMs)
    {
        var assessments = new AssessmentRepository(database);
        var record = assessments.Get(assessmentId);
        var updated = System.Text.Json.JsonSerializer.Serialize(record.Invocation! with { PerWordTimeoutMs = timeoutMs });
        using var conn = database.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
        cmd.Parameters.AddWithValue("$json", updated);
        cmd.Parameters.AddWithValue("$id", record.Invocation.InvocationId);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    private static SIL.Motif.Contract.Baselines.BaselineToken CurrentToken(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrentPublished(ProjectWorkspaceKey.Compute(database.Project))!.Token;
    }

    public void Dispose()
    {
        _pinned?.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
