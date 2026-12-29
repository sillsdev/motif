using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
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
        Assert.Equal("3 word(s) from before, 0 parsed", after.GetProperty("detail").GetString());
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

    [Theory]
    [InlineData("same", true)]
    [InlineData("another grammar", false)]
    [InlineData("file gone", false)]
    [InlineData("file changed", false)]
    public async Task ABeforeSideParsedFromAnEarlierSaveServesOnlyWhileItsSourceReadsAsTheSameGrammar(string source,
        bool served)
    {
        Prepare(keepsGrammar: true);
        await TrialAsync(Words);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-after-save");
        var parsed = Batches().Count;

        // The Before side is carried over when the Trial is queued; its source changes before the job runs.
        var second = await TrialAsync(Words, onQueued: jobId =>
        {
            if (source == "another grammar")
                // Only the present save and the candidate made from it hold the new wordform.
                FakeParser.WriteGrammarDigestWhenHolding(Parser, "epsilon", CandidateDigest);
            else if (source != "same")
            {
                var path = SourceOfTheBeforeSide(jobId);
                File.SetAttributes(path, FileAttributes.Normal);
                if (source == "file gone") File.Delete(path);
                else File.AppendAllText(path, "\n");
            }
        });

        var after = Batches().Skip(parsed).ToArray();
        if (!served)
        {
            Assert.True(Names(Assert.Single(after), Words));
            Assert.Null(second.TakenOver);
            return;
        }
        Assert.Empty(after);
        Assert.Equal(new TrialTakenOver(Words.Length, null, 0, 0)
        {
            WordsFromBefore = Words.Length,
            WordsFromEarlierSave = Words.Length,
        }, second.TakenOver);
        Assert.Contains("grammar digest of 1 Before source(s)",
            Phase(second.Result, TrialPhaseNames.ParseAfter).GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    private string SourceOfTheBeforeSide(string jobId)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var run = new AssessmentRepository(database).GetHeader(BeforeAssessmentsOf(jobId)[0])!.Invocation!;
        return run.ImportedSnapshotPath ?? run.SourcePath!;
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
    private void SaveAWordformAndCaptureAgain()
    {
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_project.FwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_project.FwDataPath, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                    TsStringUtils.MakeString("epsilon", cache.DefaultVernWs)));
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
        Action<string>? onQueued = null)
    {
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_project.FwDataPath,
            MotifProductVersion.CurrentText, _proposalId!, Words: words, Limits: limits,
                BaselineAssessmentIds: before),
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
        Assert.Equal(JobStatus.Completed, job.Status);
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
