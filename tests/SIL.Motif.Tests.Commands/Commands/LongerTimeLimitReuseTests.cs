using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A kept run with a longer time limit gives the words that fit the present one, and no others.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class LongerTimeLimitReuseTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Quick = "quick-word";
    private const string Slow = "slow-word";
    private readonly IDisposable? _pinned = FakeParser.WhenNonePinned();
    private readonly string _root = MachineScope.UniqueScratch("motif-longer-limit-");

    [Fact]
    public void ARunWhoseWordsAllFitTheShorterLimitServesThemUnparsed()
    {
        var (assess, _, log) = Seed("complete", 2000);

        var atTheLimit = assess(2000, [Quick, Slow]);

        Assert.Equal(new ParseReuseReport(2, 0, null), atTheLimit.ParseReuse);
        Assert.False(File.Exists(log));
    }

    [Theory]
    [InlineData("complete", 2000, 1999)]
    [InlineData("timed-out", 3000, 2000)]
    public void ARunHoldingAWordThatDoesNotFitServesOnlyAListWithoutIt(string outcome, int elapsedMs, int limitMs)
    {
        var (assess, path, log) = Seed(outcome, elapsedMs);

        Assert.Equal(new ParseReuseReport(1, 0, null), assess(limitMs, [Quick]).ParseReuse);
        Assert.False(File.Exists(log));

        var both = assess(limitMs, [Quick, Slow]);

        Assert.Equal(1, both.ParseReuse!.ReusedWords);
        Assert.Equal(1, both.ParseReuse.ParsedWords);
        Assert.Equal([Slow], File.ReadAllLines(log));
        using var database = ProjectMotifDatabase.Open(path);
        var assessments = new AssessmentRepository(database);
        var freshIds = both.AssessmentIds.Except(both.ServedAssessmentIds, StringComparer.Ordinal).ToArray();
        var slow = freshIds.Select(assessments.Get).SelectMany(record => record.Words!)
            .Where(word => word.Word == Slow).ToArray();
        Assert.NotEmpty(slow);
        Assert.All(slow, word => Assert.True(word.IsIncomplete));
    }

    [Fact]
    public void TimesThatJudgeAScreensCostAreNotReusedAsResults()
    {
        var (assess, path, log) = Seed("complete", 2000);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var parser = Path.Combine(_root, "parser", Path.GetFileName(FakeParser.ExecutablePath));
            Assert.NotNull(ScreenCostRule.StoredParse(new AssessmentRepository(database), [Quick, Slow],
                new TrialLimits(TimeSpan.FromMilliseconds(1999), ParserWorkLimit.Default),
                BatchInvocationEvidence.DigestFile(parser)).Parse);
        }

        var reused = assess(1999, [Quick, Slow]);
        Assert.Equal(1, reused.ParseReuse!.ReusedWords);
        Assert.Equal(1, reused.ParseReuse.ParsedWords);
        Assert.Equal([Slow], File.ReadAllLines(log));
    }

    // One kept run under 3000 ms; afterwards the slow word times out, and every word parsed is logged.
    private (Func<int, string[], AssessCommandResponse> Assess, string Path, string Log) Seed(string outcome, int elapsedMs)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        scratch.Dispose();
        Directory.CreateDirectory(_root);
        var parser = FakeParser.Copy(Path.Combine(_root, "parser"));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        var managed = Path.Combine(_root, "managed");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), managed).Succeeded);
        var log = Path.Combine(_root, "words.log");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = Quick, outcome = "complete", elapsedMs = 5, parserWork = 10 },
                new { word = Slow, outcome, elapsedMs, parserWork = 20 },
            },
        });
        Assert.Equal(0, Assess(3000, [Quick, Slow]).ParseReuse!.ReusedWords);
        FakeParser.BehaveBesideExecutable(parser, new
        {
            batchWordsLogPath = log,
            words = new object[] { new { word = Slow, outcome = "timed-out", elapsedMs = 1999, parserWork = 20 } },
        });
        return (Assess, path, log);

        AssessCommandResponse Assess(int limitMs, string[] words)
        {
            var result = TrialBaselines.Assess(path, words, managed, parser, CancellationToken.None,
                new TrialLimits(TimeSpan.FromMilliseconds(limitMs), ParserWorkLimit.Default));
            Assert.True(result.Succeeded, result.Refusal?.Message);
            return result.Value!;
        }
    }

    public void Dispose()
    {
        _pinned?.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
