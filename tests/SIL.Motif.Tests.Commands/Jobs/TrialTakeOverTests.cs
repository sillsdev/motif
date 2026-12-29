using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial takes settled words from its Before side or an earlier Trial only while nothing they rest on changed.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialTakeOverTests(PristineProjectFixture pristine) : IDisposable
{
    private static readonly string Digest = new('a', 64);
    private static readonly string CandidateDigest = new('c', 64);
    private static readonly string[] Words = [SeededProject.FirstForm, "kappa", "delta"];
    private readonly WalkthroughProject _project = new(pristine);
    private string? _parser;
    private string? _proposalId;

    private string Parser => _parser!;
    private string BatchLog => Path.Combine(_project.ManagedRoot, "batch-words.log");

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task ATrialRepeatedAfterASaveThatKeptTheGrammarParsesNoWordAndAnswersTheSame()
    {
        Prepare();
        var first = await TrialAsync(Words);
        var parsed = Batches();
        SaveAWordformAndCaptureAgain();

        var second = await TrialAsync(Words);

        Assert.Null(first.TakenOver);
        Assert.Equal(new TrialTakenOver(Words.Length, first.JobId, 0, 0), second.TakenOver);
        Assert.Equal(parsed, Batches());
        Assert.Equal(first.Answers, second.Answers);
    }

    [Fact]
    public async Task ASampleOfTheTakenWordsIsParsedWithTheOthers()
    {
        Prepare();
        var first = await TrialAsync(Words[..2]);
        var parsed = Batches().Count;

        var second = await TrialAsync(Words);

        // Fewer words than a sample holds are all parsed again.
        Assert.Equal(new TrialTakenOver(0, first.JobId, 2, 0), second.TakenOver);
        Assert.Contains(Batches().Skip(parsed), batch => Names(batch, Words));
    }

    [Fact]
    public async Task ASampledWordThatAnswersDifferentlyDropsTheWholeTakeOver()
    {
        Prepare();
        var first = await TrialAsync(Words[..2]);
        // Listing any word replaces the fake's own answer for the first form, so it is listed again.
        Behave(new
        {
            words = new object[]
            {
                new { word = SeededProject.FirstForm, outcome = "complete" }, new { word = "kappa", outcome = "capped" },
            },
        });

        var second = await TrialAsync(Words);

        Assert.Equal(0, second.TakenOver!.Words);
        Assert.Equal(first.JobId, second.TakenOver.SourceTrialJobId);
        Assert.Equal(1, second.TakenOver.SampleDifferences);
        Assert.Contains("kappa capped", second.Answers);
    }

    [Fact]
    public async Task ASourceWithADamagedRowGivesNothingAndEveryWordIsParsed()
    {
        Prepare();
        var first = await TrialAsync(Words);
        var parsed = Batches().Count;
        DamageTheWordRowsOf(first.JobId);

        var second = await TrialAsync(Words);

        Assert.Equal(new TrialTakenOver(0, first.JobId, 0, 0) { SourceUnreadable = true }, second.TakenOver);
        Assert.Equal(first.Answers, second.Answers);
        Assert.Contains(Batches().Skip(parsed), batch => Names(batch, Words));
    }

    [Fact]
    public async Task ASampledDifferenceAmongMoreWordsThanASampleParsesTheTakenOnesAsWell()
    {
        Prepare();
        var stored = Enumerable.Range(0, 25).Select(index => $"word{index:00}").ToArray();
        string[] words = [.. stored, "extra"];
        var sample = new StoredParses("sha256:" + CandidateDigest, "", []).Sample(stored);
        var odd = sample[0];
        var first = await TrialAsync(stored);
        var parsed = Batches().Count;
        Behave(new { words = new object[] { new { word = odd, outcome = "capped" } } });

        var second = await TrialAsync(words);

        Assert.Equal(new TrialTakenOver(0, first.JobId, StoredParses.SampleSize, 1), second.TakenOver);
        var batches = Batches().Skip(parsed).ToArray();
        Assert.Contains(batches, batch => Names(batch, [.. sample, "extra"]));
        // The second parse resumes what the first one parsed, so only the words that had been taken reach the parser.
        Assert.Contains(batches, batch => Names(batch, [.. stored.Except(sample, StringComparer.Ordinal)]));
        var unchanged = first.Answers[0].Split(' ')[1];
        Assert.Equal(words.Select(word => word + " " + (word == odd ? "capped" : unchanged))
            .Order(StringComparer.Ordinal), second.Answers);
    }

    [Theory]
    [InlineData("grammar")]
    [InlineData("work-limit")]
    [InlineData("parser")]
    public async Task NothingIsTakenOnceTheGrammarTheLimitOrTheParserChanged(string change)
    {
        Prepare();
        await TrialAsync(Words);
        var parsed = Batches().Count;
        TrialLimits? limits = null;
        if (change == "grammar") ChangesTheGrammar(new string('b', 64));
        else if (change == "work-limit") limits = new TrialLimits(TimeSpan.FromSeconds(60), new ParserWorkLimit(123_456));
        else
        {
            _parser = FakeParser.CopyReportingVersion(Path.Combine(_project.ManagedRoot, "other-parser"), "9.9.9");
            FakeParser.WriteGrammarDigest(Parser, Digest);
            ChangesTheGrammar(CandidateDigest);
            Behave(new { });
        }

        var second = await TrialAsync(Words, limits);

        Assert.Null(second.TakenOver);
        Assert.Contains(Batches().Skip(parsed), batch => Names(batch, Words));
    }

    [Fact]
    public async Task AProposalThatKeepsTheGrammarParsesNoWordAfterTheBeforeSide()
    {
        Prepare(keepsGrammar: true);

        var trial = await TrialAsync(Words);

        Assert.True(Names(Assert.Single(Batches()), Words));
        var takenOver = trial.Result.GetProperty("takenOver");
        Assert.Equal(Words.Length, takenOver.GetProperty("Words").GetInt32());
        Assert.Equal(Words.Length, takenOver.GetProperty("WordsFromBefore").GetInt32());
        Assert.Equal(JsonValueKind.Null, takenOver.GetProperty("SourceTrialJobId").ValueKind);
        var after = Phase(trial.Result, TrialPhaseNames.ParseAfter);
        Assert.Equal(TrialPhaseNames.Reused, after.GetProperty("note").GetString());
        Assert.Equal("0 parsed, 0 of them sampled; 3 taken, 3 from before", after.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task AGrammarTheParserDigestsDifferentlyTakesNothingFromTheBeforeSide()
    {
        Prepare();

        var trial = await TrialAsync(Words);

        Assert.Equal(2, Batches().Count(batch => Names(batch, Words)));
        Assert.Null(trial.TakenOver);
    }

    [Fact]
    public async Task AWordStoppedOnTheBeforeSideIsParsedAgain()
    {
        Prepare(keepsGrammar: true);
        var words = Enumerable.Range(0, 25).Select(index => $"word{index:00}").ToArray();
        Behave(new { words = new object[] { new { word = "word00", outcome = "capped" } } });
        var sample = new StoredParses("sha256:" + Digest, "", []).Sample(words[1..]);

        var trial = await TrialAsync(words);

        Assert.Contains(Batches(), batch => Names(batch, [.. sample, "word00"]));
        Assert.Equal(words.Length - 1 - sample.Count,
            trial.Result.GetProperty("takenOver").GetProperty("WordsFromBefore").GetInt32());
        Assert.Contains("word00 capped", trial.Answers);
    }

    [Fact]
    public async Task FewerBeforeWordsFromAnotherFileThanASampleIsWorthAreAllParsed()
    {
        Prepare(keepsGrammar: true);
        await TrialAsync(Words);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-after-save");
        var parsed = Batches().Count;

        var second = await TrialAsync(Words);

        // The Before side is the earlier save's, so its rows need a sample, and three are too few to be worth one.
        Assert.True(Names(Assert.Single(Batches().Skip(parsed)), Words));
        Assert.Null(second.TakenOver);
    }

    [Fact]
    public async Task ABeforeSideFromAnotherFileGivesItsWordsOnceASampleAgrees()
    {
        Prepare(keepsGrammar: true);
        await TrialAsync(Many);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-sampled");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many);

        Assert.Equal(StoredParses.OtherFileSampleSize, Assert.Single(Batches().Skip(parsed)).Split(',').Length);
        Assert.Equal(Many.Length - StoredParses.OtherFileSampleSize, second.TakenOver!.Words);
        Assert.Equal(second.TakenOver.Words, second.TakenOver.WordsFromBefore);
        Assert.Equal(StoredParses.OtherFileSampleSize, second.TakenOver.SampledWords);
        Assert.Null(second.TakenOver.Warning);
        Assert.Equal("200 parsed, 200 of them sampled; 250 taken, 250 from before",
            Phase(second.Result, TrialPhaseNames.ParseAfter).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task AWrongBoundRowIsWarnedAboutOnceAndTheNextTrialParsesItsRunsWordsAgain()
    {
        Prepare(keepsGrammar: true);
        var first = await TrialAsync(Many);
        SaveWordformsAndCaptureAgain(Many);
        Bind(BeforeAssessmentsOf(first.JobId));
        NewProposal("take-over-wrong-row");
        var parsed = Batches().Count;
        var odd = "";

        // Every word is a gain target, so whichever the sample hits is a word the gate judges.
        var second = await TrialAsync(Many, gain: Many, onQueued: jobId =>
        {
            odd = SampleOf(jobId)[0];
            Behave(new { words = new[] { Analysed(odd) } });
        });

        Assert.Equal(0, second.TakenOver!.Words);
        Assert.Equal([odd], second.TakenOver.WrongBaselineWords!);
        Assert.StartsWith("1 stored Baseline result(s) disagree with a fresh parse: " + odd + ".",
            second.TakenOver.Warning, StringComparison.Ordinal);
        Assert.Contains("--all-wordforms", second.TakenOver.Warning, StringComparison.Ordinal);
        // The sample's fresh answers stand, so no word is parsed twice.
        Assert.Equal(Many.Length, Batches().Skip(parsed).Sum(batch => batch.Split(',').Length));
        var report = ReportOf(second.JobId);
        Assert.Contains(report.Limitations, item => item.Code == TrialGateEvaluation.BaselineRowsDisagree);
        Assert.Contains(report.Gate!.Holds!, hold => hold.Kind == TrialHoldKind.NotMeasuredCases);
        parsed = Batches().Count;

        // The same Proposal again, with no command in between: the Before side parses the Baseline afresh.
        var third = await TrialAsync(Many, gain: Many);

        Assert.Equal(Many.Length, Batches().Skip(parsed).First().Split(',').Length);
        Assert.Null(third.TakenOver!.Warning);
        var rerun = ReportOf(third.JobId);
        Assert.DoesNotContain(rerun.Limitations, item => item.Code == TrialGateEvaluation.BaselineRowsDisagree);
        Assert.DoesNotContain(rerun.Gate!.Holds ?? [], hold => hold.Kind == TrialHoldKind.NotMeasuredCases);
        parsed = Batches().Count;

        var fourth = await TrialAsync(Many, gain: Many);

        // The fresh Before rows serve and every After word is taken, so nothing is parsed.
        Assert.Empty(Batches().Skip(parsed));
        Assert.Equal((Many.Length, null), (fourth.TakenOver!.Words, fourth.TakenOver.Warning));
    }

    [Fact]
    public async Task AMeasurementOfThisBaselineServesItsWordsAheadOfBoundRows()
    {
        Prepare(keepsGrammar: true);
        var first = await TrialAsync(Many);
        SaveWordformsAndCaptureAgain(Many);
        Bind(BeforeAssessmentsOf(first.JobId));
        // One word stops in the measurement, so its bound row is the only finished one.
        Behave(new { words = new[] { new { word = "word007", outcome = "capped" } } });
        var assessed = AssessCommand.Assess(
            new AssessRequest(_project.FwDataPath, new SelectionRequest(true, [], [], false, null)),
            _project.ManagedRoot, Parser, null, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Behave(new { });
        NewProposal("take-over-after-assess");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many);

        // The Before side parses nothing, and only the word that still rests on a bound row is parsed After.
        var after = Assert.Single(Batches().Skip(parsed)).Split(',');
        Assert.Contains("word007", after);
        Assert.Equal(StoredParses.SampleSize + 1, after.Length);
        Assert.Null(second.TakenOver!.Warning);
    }

    [Fact]
    public async Task AWrongRowOfALowercaseFormLeavesTheCapitalisedWordUnmeasured()
    {
        Prepare(keepsGrammar: true);
        var capitalised = Enumerable.Range(0, 250).Select(index => $"Word{index:000}").ToArray();
        var first = await TrialAsync(capitalised);
        SaveWordformsAndCaptureAgain(capitalised);
        Bind(BeforeAssessmentsOf(first.JobId));
        NewProposal("take-over-wrong-lowercase");
        var parsed = capitalised.Concat(capitalised.Select(word => word.ToLowerInvariant())).ToArray();
        var odd = "";

        var second = await TrialAsync(capitalised, gain: capitalised, onQueued: jobId =>
        {
            var sample = SampleOf(jobId, parsed);
            odd = sample.First(word => word[0] == 'w' && !sample.Contains("W" + word[1..]));
            Behave(new { words = new[] { Analysed(odd) } });
        });

        Assert.Equal([odd], second.TakenOver!.WrongBaselineWords!);
        Assert.Contains(ReportOf(second.JobId).Gate!.Holds!, hold => hold.Kind == TrialHoldKind.NotMeasuredCases);
    }

    [Fact]
    public async Task EachRunGivesItsWordsOnlyOnItsOwnSample()
    {
        Prepare(keepsGrammar: true);
        var larger = Many[..400];
        var smaller = Enumerable.Range(0, 60).Select(index => $"other{index:00}").ToArray();
        var first = await TrialAsync(larger);
        NewProposal("take-over-second-run");
        var other = await TrialAsync(smaller);
        SaveWordformsAndCaptureAgain([.. larger, .. smaller]);
        Bind([.. BeforeAssessmentsOf(first.JobId), .. BeforeAssessmentsOf(other.JobId)]);
        NewProposal("take-over-two-runs");
        var parsed = Batches().Count;
        string[] drawn = [];

        // The smaller run draws its floor, and half of that stops.
        var third = await TrialAsync([.. larger, .. smaller], onQueued: jobId =>
        {
            drawn = SampleOf(jobId, smaller, StoredParses.RunSampleFloor);
            Behave(new { words = drawn.Take(15).Select(word => new { word, outcome = "memory-capped" }).ToArray() });
        });

        var batches = Batches().Skip(parsed).SelectMany(batch => batch.Split(',')).ToArray();
        Assert.All(smaller, word => Assert.Contains(word, batches));
        Assert.Equal((400 - 174, 0), (third.TakenOver!.Words, third.TakenOver.SampleDifferences));
        Assert.Equal(174 + 60, batches.Distinct().Count());
    }

    [Fact]
    public async Task ASampleThatComparesTooFewWordsParsesEveryWord()
    {
        Prepare(keepsGrammar: true);
        await TrialAsync(Many);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-stopped-sample");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many, onQueued: jobId => Behave(new
        {
            words = SampleOf(jobId).Take(60).Select(word => new { word, outcome = "memory-capped" }).ToArray(),
        }));

        Assert.Equal(0, second.TakenOver!.Words);
        Assert.Contains("only 140 sampled word(s)", second.TakenOver.NotTakenReason, StringComparison.Ordinal);
        // A second batch takes the sample's fresh answers from the first, so count the words across them.
        Assert.Equal(Many.Length, Batches().Skip(parsed).SelectMany(batch => batch.Split(',')).Distinct().Count());
    }

    [Fact]
    public async Task AChangedGrammarParsesEveryWordOfABeforeSideFromAnotherFile()
    {
        Prepare();
        await TrialAsync(Many);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-changed-grammar");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many);

        Assert.Null(second.TakenOver);
        Assert.Equal(Many.Length, Assert.Single(Batches().Skip(parsed)).Split(',').Length);
    }

    private static readonly string[] Many = Enumerable.Range(0, 450).Select(index => $"word{index:000}").ToArray();

    // The Trial's own choice of the rows it checks, by its job id.
    private static string[] SampleOf(string jobId, string[]? words = null, int count = StoredParses.OtherFileSampleSize) =>
        (words ?? Many)
            .OrderBy(word => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jobId + "\n" + word))),
                StringComparer.Ordinal)
            .Take(count).ToArray();

    private static object Analysed(string word) => new
    {
        word,
        outcome = "complete",
        analyses = new[]
        {
            new
            {
                morphs = new[]
                {
                    new
                    {
                        form = Guid.NewGuid().ToString("D"), msa = Guid.NewGuid().ToString("D"),
                        inflType = (string?)null, guessedString = (string?)null,
                    },
                },
            },
        },
    };

    private void Bind(IReadOnlyList<string> assessmentIds)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var project = new ProjectLocator(Path.GetFullPath(_project.FwDataPath),
            Path.GetFileNameWithoutExtension(_project.FwDataPath));
        var current = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.Token;
        new BeforeAssessmentBindingRepository(database).BindAll([.. assessmentIds], current.SemanticIdentity);
    }

    private ReportView ReportOf(string jobId)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var reports = new ReviewReportRepository(database);
        return reports.ReadManifest(new ReviewReportId(reports.ReadLatestForTrial(jobId)!.Value.ReportId))!.Summary;
    }

    [Theory]
    [InlineData(60, 60, 123_456, true)]
    // A word that finished inside a shorter time limit finishes inside a longer one.
    [InlineData(30, 60, 123_456, true)]
    [InlineData(60, 30, 123_456, false)]
    [InlineData(null, 60, 123_456, false)]
    [InlineData(60, 60, 100_000, false)]
    public async Task BeforeWordsServeOnlyUnderLimitsThatCannotChangeTheirAnswer(int? stored, int seconds, int work,
        bool served)
    {
        Prepare(keepsGrammar: true);
        var first = await TrialAsync(Words, new TrialLimits(
            stored is { } time ? TimeSpan.FromSeconds(time) : null, new ParserWorkLimit(123_456)));
        NewProposal("take-over-other-limits");
        var parsed = Batches().Count;

        var second = await TrialAsync(Words, new TrialLimits(TimeSpan.FromSeconds(seconds), new ParserWorkLimit(work)),
            BeforeAssessmentsOf(first.JobId));

        Assert.Equal(served ? Words.Length : 0, second.TakenOver?.WordsFromBefore ?? 0);
        Assert.Equal(served ? 0 : 1, Batches().Skip(parsed).Count(batch => Names(batch, Words)));
    }

    [Fact]
    public async Task AStoredRowIsOfferedWithoutTheSignatureItsOwnProjectGaveIt()
    {
        Prepare(keepsGrammar: true);
        var first = await TrialAsync(Words);
        BatchInvocationEvidence run;
        using (var database = ProjectMotifDatabase.Open(_project.FwDataPath))
            run = new AssessmentRepository(database).GetHeader(BeforeAssessmentsOf(first.JobId)[0])!.Invocation!;
        var reading = new ReadingSignatureReader(null).Capture(new ParseAnalysis(
            [new ParseMorph(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), null, null)]));
        var word = new SIL.Motif.Host.Parser.AssessedWord("kappa", "analysed", [])
        {
            Morphology = new ParseWordEvidence("v1", 0, "kappa", 1, false, false, false, [reading], []),
        };

        var stored = new StoredParses("sha256:" + Digest, first.JobId, [(word, run)]);

        // A project that cannot verify the reading gives it no signature, so it cannot read as unchanged.
        var offered = Assert.Single(stored.Parsed("kappa").Row.Morphology!.Analyses);
        Assert.Null(new ReadingSignatureReader(null).CaptureVerified(offered).Signature);
    }

    private IReadOnlyList<string> BeforeAssessmentsOf(string jobId)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT InputJson FROM JobPayloads WHERE JobId = $id";
        command.Parameters.AddWithValue("$id", jobId);
        using var input = JsonDocument.Parse((string)command.ExecuteScalar()!);
        return input.RootElement.GetProperty("baselineAssessmentIds").EnumerateArray()
            .Select(id => id.GetString()!).ToArray();
    }

    private static JsonElement Phase(JsonElement result, string name) => result.GetProperty("phases")
        .EnumerateArray().Single(phase => phase.GetProperty("name").GetString() == name);

    // The candidate holds the Proposal's gloss, so the parser can be told it is another grammar.
    private void ChangesTheGrammar(string digest) =>
        FakeParser.WriteGrammarDigestWhenHolding(Parser, "measured gloss", digest);

    // The source gets word rows of its own first, so no other Assessment reads the damaged ones.
    private void DamageTheWordRowsOf(string jobId)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var result = new JobRepository(database).Get(jobId)!.ResultJson!;
        using var document = JsonDocument.Parse(result);
        var ids = document.RootElement.GetProperty("assessmentIds").EnumerateArray()
            .Select(id => id.GetString()!).ToArray();
        using var connection = database.OpenConnection();
        foreach (var id in ids)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO ResultLayers (BaseLayerId, ElapsedMs, UntimedWords, TimedElapsedMs, TimedParserWork)
                SELECT NULL, ElapsedMs, UntimedWords, TimedElapsedMs, TimedParserWork
                FROM ResultLayers JOIN Assessments USING (LayerId) WHERE AssessmentId = $id;
                INSERT OR REPLACE INTO WordResults
                WITH RECURSIVE chain(LayerId) AS (
                    SELECT LayerId FROM Assessments WHERE AssessmentId = $id
                    UNION ALL
                    SELECT l.BaseLayerId FROM ResultLayers l JOIN chain USING (LayerId) WHERE l.BaseLayerId IS NOT NULL)
                SELECT (SELECT MAX(LayerId) FROM ResultLayers), Word, Ordinal, Ending, ElapsedMs, ParserWork, Readings,
                    JudgementId, '{'
                FROM WordResults WHERE LayerId IN (SELECT LayerId FROM chain) ORDER BY LayerId;
                UPDATE Assessments SET LayerId = (SELECT MAX(LayerId) FROM ResultLayers) WHERE AssessmentId = $id;
                """;
            command.Parameters.AddWithValue("$id", id);
            Assert.True(command.ExecuteNonQuery() > 2);
        }
    }

    private static bool Names(string batch, string[] words) =>
        batch.Split(',').Order(StringComparer.Ordinal).SequenceEqual(words.Order(StringComparer.Ordinal));

    private void Prepare(bool keepsGrammar = false)
    {
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
        FakeParser.WriteGrammarDigest(Parser, Digest);
        if (!keepsGrammar) ChangesTheGrammar(CandidateDigest);
        Behave(new { });
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(_project.FwDataPath), _project.ManagedRoot).Succeeded);
        NewProposal("take-over");
    }

    private void NewProposal(string name)
    {
        var created = ProposalCommands.New(new(_project.FwDataPath, MotifProductVersion.CurrentText,
            name, "A Trial run twice."), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_project.FwDataPath,
            MotifProductVersion.CurrentText, name,
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_project.Seed.FirstSenseId).Value,
            "en", "measured gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        _proposalId = created.Value!.ProposalId;
    }

    // A wordform is no part of the grammar, so only the Baseline changes.
    private void SaveAWordformAndCaptureAgain() => SaveWordformsAndCaptureAgain(["epsilon"]);

    private void SaveWordformsAndCaptureAgain(IReadOnlyList<string> words)
    {
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_project.FwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_project.FwDataPath, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                foreach (var word in words) factory.Create(TsStringUtils.MakeString(word, cache.DefaultVernWs));
            });
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(_project.FwDataPath), _project.ManagedRoot).Succeeded);
    }

    // Every batch logs its words; the file is written again with the log path whenever a test changes the answers.
    private void Behave(object behaviour)
    {
        var node = JsonSerializer.SerializeToNode(behaviour)!.AsObject();
        node["batchWordsLogPath"] = BatchLog;
        FakeParser.BehaveBesideExecutable(Parser, node);
    }

    // Both sides' batches, so a test counts from after the first Trial.
    private IReadOnlyList<string> Batches() => File.Exists(BatchLog) ? File.ReadAllLines(BatchLog) : [];

    private async Task<(string JobId, TrialTakenOver? TakenOver, IReadOnlyList<string> Answers, JsonElement Result)>
        TrialAsync(
        string[] words, TrialLimits? limits = null, IReadOnlyList<string>? before = null,
        Action<string>? onQueued = null, IReadOnlyList<string>? gain = null)
    {
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_project.FwDataPath,
            MotifProductVersion.CurrentText, _proposalId!, Words: words, Limits: limits,
                BaselineAssessmentIds: before) { ExpectedGain = gain },
            _project.ManagedRoot, Parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        onQueued?.Invoke(queued.Value!.Job.JobId);
        var project = new ProjectLocator(Path.GetFullPath(_project.FwDataPath),
            Path.GetFileNameWithoutExtension(_project.FwDataPath));
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var baselines = new BaselineRepository(database);
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)!.Token);
        using var invoker = new PanGlossInvoker(Parser);
        var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project,
            new RunnerOptions { Root = Path.Combine(_project.ManagedRoot, "runner"), ParserPath = Parser },
            invoker, "take-over-runner", lanes);
        await loop.RunUntilIdleAsync(CancellationToken.None);

        var job = new JobRepository(database).Get(queued.Value!.Job.JobId)!;
        Assert.True(job.Status == JobStatus.Completed, job.ToString());
        using var result = JsonDocument.Parse(job.ResultJson!);
        var takenOver = result.RootElement.TryGetProperty("takenOver", out var taken)
            ? taken.Deserialize<TrialTakenOver>(SIL.Motif.Contract.MotifJson.CreateOptions()) : null;
        var assessments = new AssessmentRepository(database);
        var coverage = result.RootElement.GetProperty("assessmentIds").EnumerateArray()
            .Select(id => assessments.Get(id.GetString()!)).First(record => record.Kind == "Coverage");
        return (job.JobId, takenOver,
            coverage.Words!.Select(word => word.Word + " " + word.Outcome).Order(StringComparer.Ordinal).ToArray(),
            result.RootElement.Clone());
    }
}
