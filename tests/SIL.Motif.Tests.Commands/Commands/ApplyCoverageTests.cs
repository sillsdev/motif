using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Each Apply records the coverage of the grammar it saved from what its Trial parsed and, for the other words, from an
/// earlier whole-list measurement. The fake parser answers each word the same way whichever run asks.
/// </summary>
public sealed class ApplyCoverageTests(PristineProjectFixture pristine, ITestOutputHelper output)
    : IClassFixture<PristineProjectFixture>
{
    private static readonly string[] Words = ["motifa", "motifb", "motifc", "motifd", "motife", "motiff"];
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);
    private static string ProductVersion => MotifProductVersion.CurrentText;

    [Fact]
    public async Task ApplyAfterAWholeListTrialRecordsWhatGrammarProgressSaysOfThatGrammar()
    {
        using var lane = new Lane(pristine);

        var row = await lane.TrialAndApply("motifa", output);
        Assert.Equal(ProgressCoverageSource.WholeCorpus, row.Coverage?.Basis);
        Assert.NotNull(row.Coverage!.ListHash);
        Assert.NotNull(row.Coverage.Parser);
        Assert.NotNull(row.Coverage.WorkLimit);
        lane.Assess();
        var progress = lane.Progress(output);
        Assert.Equal(Share(progress, "1"), row.TokenCoverage!.Value, 6);
        Assert.Equal(Share(progress, "2"), row.TypeCoverage!.Value, 6);
        Assert.Equal(0, row.Delta!.AdHocRules);
        Assert.Equal(0, row.Inventory!.AdHocRules);
        Assert.Null(lane.TrialNotice);
        Assert.DoesNotContain("coverage", lane.ApplyNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AWordListWithNoCountsGivesNoTokenShareAndNeverCountsLinesAsTokens()
    {
        using var lane = new Lane(pristine, counted: false);

        var row = await lane.TrialAndApply("motifa", output);

        Assert.Null(row.TokenCoverage);
        Assert.Contains("tokenCoverage", row.Unavailable![ProgressUnavailable.NoWordCounts]);
        Assert.NotNull(row.TypeCoverage);
        Assert.Null(row.Coverage!.CountedTokens);
    }

    [Fact]
    public async Task ApplyOfAPartialTrialWithNoEarlierMeasurementRecordsNoCoverage()
    {
        using var lane = new Lane(pristine);

        var row = await lane.TrialAndApply("motifa", output, ["motifa"]);

        Assert.StartsWith("Its Apply will record no coverage", lane.TrialNotice);
        Assert.Contains("motif assess", lane.TrialNotice);
        Assert.Contains("This Apply recorded no coverage", lane.ApplyNote);
        Assert.Contains("for later Applies", lane.ApplyNote);
        Assert.Null(row.TypeCoverage);
        Assert.Null(row.Coverage);
        Assert.Contains("typeCoverage", row.Unavailable![ProgressUnavailable.NoBase]);
        Assert.NotNull(row.StructureDebt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProgressReadsEverySavedMeasurementOfTheSourcesWordsWhicheverRunsTookThem(bool threeSources)
    {
        using var lane = new Lane(pristine);
        if (threeSources)
        {
            lane.AddSource("SECOND", "second.txt", Words[..2]);
            lane.AddSource("THIRD", "third.txt", Words[2..4]);
        }
        // More words than the Sources hold, as a list that also takes the project's wordforms does.
        lane.Assess([.. Words, "motifg"]);

        var progress = lane.Progress(output);

        var types = progress.Measures.Single(row => row.Id == "2");
        Assert.Equal(GrammarProgressStatus.Current, types.Status);
        Assert.Equal(Words.Length, types.Value!.Value.GetProperty("adjudicated").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProgressGivesNoCoverageFromAMeasurementOfAnotherParserBuildOrWorkLimit(bool workLimit)
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        if (workLimit) lane.SetWorkLimit(1234);
        else lane.ChangeParserBuild();

        var types = lane.Progress(output).Measures.Single(row => row.Id == "2");

        Assert.Equal(GrammarProgressStatus.Unavailable, types.Status);
        Assert.Contains($"{Words.Length} of {Words.Length} word(s)", types.Reason);
        Assert.Contains($"motif assess \"{lane.Path}\"", types.Reason);
    }

    [Fact]
    public void ALaterSearchStoppedByTheClockDoesNotDisplaceAnEarlierResult()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        var before = lane.Progress(output).Measures.Single(row => row.Id == "2").Value!.Value.GetRawText();
        lane.Answer("motifb", "timed-out");
        lane.Assess(["motifb"], timeLimitMs: 1);

        var types = lane.Progress(output).Measures.Single(row => row.Id == "2");

        Assert.Equal(before, types.Value!.Value.GetRawText());
    }

    [Fact]
    public void AWordOnlyAStoppedClockAnsweredLeavesNoShare()
    {
        using var lane = new Lane(pristine);
        lane.Answer("motifb", "timed-out");
        lane.Assess();

        var types = lane.Progress(output).Measures.Single(row => row.Id == "2");

        Assert.Equal(GrammarProgressStatus.Unavailable, types.Status);
        Assert.Contains($"1 of {Words.Length} word(s)", types.Reason);
        Assert.Contains("1 of them stopped at a time or memory limit", types.Reason);
    }

    [Fact]
    public void ARerunUnderAWiderWorkLimitDoesNotCount()
    {
        using var lane = new Lane(pristine);
        lane.Answer("motifb", "capped");
        var first = lane.Assess();
        var before = lane.Progress(output).Measures.Single(row => row.Id == "2");
        lane.Answer("motifb", "complete");
        lane.Assess(["motifb"], replaces: first, workLimit: 200_000_000);

        var after = lane.Progress(output).Measures.Single(row => row.Id == "2");

        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.Value?.GetRawText(), after.Value?.GetRawText());
    }

    [Fact]
    public void ApprovalsSavedAfterTheWordsWereParsedAreNotShownAsCurrent()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        var first = lane.Progress(output);
        Assert.Equal(GrammarProgressStatus.Current, first.Measures.Single(row => row.Id == "9").Status);
        lane.AddSource("SECOND", "second.txt", Words[..2]);

        var doubled = lane.Progress(output).Measures.Single(row => row.Id == "9");

        Assert.Equal(GrammarProgressStatus.Stale, doubled.Status);
        Assert.Contains("approvals", doubled.Reason);
    }

    [Fact]
    public async Task OneWholeListAssessStartsAChainThatEveryLaterPartialApplyContinues()
    {
        using var lane = new Lane(pristine);
        lane.Assess();

        ProgressEvent row = null!;
        for (var index = 0; index < 5; index++)
        {
            row = await lane.TrialAndApply(Words[index], output, [Words[index]]);
            Assert.Equal(ProgressCoverageSource.BaselineAndAffectedTrial, row.Coverage?.Basis);
            Assert.Equal((index + 1, 1, 5), (row.Coverage!.AppliesSinceWholeList, row.Coverage.Measured, row.Coverage.Carried));
        }
        lane.Discard(Words[5]);
        lane.Undo();
        var after = await lane.TrialAndApply(Words[5], output, [Words[5]]);

        Assert.Equal(5, after.Coverage?.AppliesSinceWholeList);
        lane.Assess();
        var progress = lane.Progress(output);
        Assert.Equal(Share(progress, "1"), after.TokenCoverage!.Value, 6);
        Assert.Equal(Share(progress, "2"), after.TypeCoverage!.Value, 6);
        var whole = await lane.TrialAndApply(Words[4], output);
        Assert.Equal((ProgressCoverageSource.WholeCorpus, 0),
            (whole.Coverage!.Basis, whole.Coverage.AppliesSinceWholeList));
    }

    [Fact]
    public async Task AChangedParserBreaksTheChainAndSaysSo()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        lane.ChangeParserBuild();

        var row = await lane.TrialAndApply("motifa", output, ["motifa"]);

        Assert.Null(row.TypeCoverage);
        Assert.Contains("typeCoverage", row.Unavailable![ProgressUnavailable.NoBase]);
    }

    [Fact]
    public async Task AMeasureThatFailsIsLeftOutAndTheApplyStillSucceeds()
    {
        using var lane = new Lane(pristine);

        var row = await lane.TrialAndApply("motifa", output, beforeApply: lane.RemoveWordList);

        Assert.Equal("applied", row.Outcome);
        Assert.Null(row.TypeCoverage);
        Assert.Contains(row.Unavailable!, pair => pair.Value.Contains("typeCoverage"));
        Assert.NotNull(row.StructureDebt);
    }

    [Fact]
    public async Task ATrialsNoticeSaysWhyAWritingSystemThatCannotBeReadLeavesNoCoverage()
    {
        using var lane = new Lane(pristine);
        string? notice = null;

        await lane.TrialAndApply("motifa", output, beforeApply: () =>
        {
            lane.ReadWordsFromAFolder();
            notice = lane.ForTrialWithDamagedWritingSystems();
        });

        Assert.Contains("writing system could not be read", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProjectWithNoWritingSystemFileStillComposesItsCoverage()
    {
        using var lane = new Lane(pristine);
        await lane.TrialAndApply("motifa", output);
        lane.ReadWordsFromAFolder();

        Assert.Equal(Words.Length, lane.WordsListedWithoutWritingSystems());
    }

    [Fact]
    public async Task TheHeldMeasurementOutlivesTheRemovalOfUnusedEvidence()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        await lane.TrialAndApply("motifa", output, ["motifa"]);

        lane.RemoveUnusedEvidence();
        var row = await lane.TrialAndApply("motifb", output, ["motifb"]);

        Assert.Equal(2, row.Coverage?.AppliesSinceWholeList);
    }

    [Fact]
    public void AnApplyWithNoTrialRecordsNoCoverageAndSaysSo()
    {
        using var lane = new Lane(pristine);
        lane.Assess();

        var row = lane.ApplyWithoutTrial();

        Assert.Null(row.TypeCoverage);
        Assert.Null(row.Coverage);
        Assert.Contains(row.Unavailable!, pair => pair.Value.Contains("typeCoverage"));
        Assert.StartsWith("This Apply recorded no coverage", row.CoverageNotice);
        Assert.NotNull(row.StructureDebt);
    }

    [Fact]
    public void ARowFromBeforeTheObjectCountsNamesThemAsNotRecorded()
    {
        using var lane = new Lane(pristine);
        lane.AppendOldRow();

        var row = Assert.Single(lane.Events());

        Assert.Null(row.Inventory);
        Assert.Equal(["inventory", "delta.adHocRules"], row.Unavailable![ProgressUnavailable.NotRecorded]);
    }

    [Fact]
    public async Task ABaseMeasuredUnderAnotherTimeLimitStillCarriesThroughAnAffectedTrial()
    {
        using var lane = new Lane(pristine);
        lane.Assess(timeLimitMs: 70_000);

        var row = await lane.TrialAndApply("motifa", output, ["motifa"]);

        Assert.Equal(ProgressCoverageSource.BaselineAndAffectedTrial, row.Coverage?.Basis);
        Assert.True(row.Coverage!.Carried > 0);
        lane.Assess();
        Assert.Equal(Share(lane.Progress(output), "2"), row.TypeCoverage!.Value, 6);
    }

    [Fact]
    public async Task ACarriedWordThatStoppedAtTheTimeLimitLeavesCoverageOut()
    {
        using var lane = new Lane(pristine);
        lane.Answer("motife", "timed-out");
        lane.Assess();

        var row = await lane.TrialAndApply("motifa", output, ["motifa"]);

        Assert.Null(row.TypeCoverage);
        Assert.Contains("typeCoverage", row.Unavailable![ProgressUnavailable.StoppedByClock]);
        Assert.Contains("1 word(s) stopped at a time or memory limit", lane.ApplyNote);
        Assert.Contains("--time-limit-ms <a longer limit>", lane.ApplyNote);
    }

    [Fact]
    public async Task AnAllWordsRetrialAfterTheParserChangedGivesTheApplyItsFigures()
    {
        using var lane = new Lane(pristine);
        lane.Assess();

        var row = await lane.TrialAndApply("motifa", output, ["motifa"], retrialAfter: lane.ChangeParserBuild);

        Assert.Equal(ProgressCoverageSource.WholeCorpus, row.Coverage?.Basis);
    }

    [Fact]
    public async Task ATrialGivenWordsByNameCarriesNothing()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        lane.Named = ["motifa"];

        var row = await lane.TrialAndApply("motifa", output);

        Assert.Null(row.TypeCoverage);
        Assert.Contains("typeCoverage", row.Unavailable![ProgressUnavailable.WordListTrialOnly]);
    }

    [Fact]
    public async Task AWholeListAssessedInPartsStartsTheRecord()
    {
        using var lane = new Lane(pristine);
        // The store keeps the widest run and the newest, so these two parts are both still held.
        lane.Assess(Words[..4]);
        lane.Assess(Words[4..]);

        var row = await lane.TrialAndApply("motifa", output, ["motifa"]);

        Assert.Equal(ProgressCoverageSource.BaselineAndAffectedTrial, row.Coverage?.Basis);
        lane.Assess();
        Assert.Equal(Share(lane.Progress(output), "2"), row.TypeCoverage!.Value, 6);
    }

    [Fact]
    public async Task AChangedCanaryWordLeavesCoverageOut()
    {
        using var lane = new Lane(pristine);
        // Only a word the grammar parsed to a reading before can count as a changed canary word.
        lane.GiveReadings = true;
        lane.Canary(3);
        foreach (var word in Words[1..]) lane.Answer(word, "complete");
        lane.Assess();
        foreach (var word in Words[1..]) lane.Answer(word, "not-found");

        var row = await lane.TrialAndApply("motifa", output, ["motifa"]);


        Assert.Null(row.TypeCoverage);
        Assert.Contains("typeCoverage", row.Unavailable![ProgressUnavailable.CanaryChanged]);
    }

    [Fact]
    public async Task ATrialOlderThanTheLastApplyDescribesNoFigure()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        await lane.TrialAndApply("motifa", output, ["motifa"]);
        var older = lane.Trial;
        await lane.TrialAndApply("motifb", output, ["motifb"]);

        var outcome = lane.Compose(older);

        Assert.Equal(ProgressUnavailable.GrammarNotTrialled, outcome.Reason);
    }

    [Fact]
    public async Task ASourceAddedAfterTheTrialCarriesNothing()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        await lane.TrialAndApply("motifa", output, ["motifa"]);
        var added = new SourceListEntry("OLD", "Older list", SourceKind.NonWord, "", "", null, null, Path: "old.txt");

        var outcome = lane.Compose(lane.Trial, added);

        Assert.Equal(ProgressUnavailable.WordsUnmeasured, outcome.Reason);
        Assert.Contains("Sources differ", outcome.Detail);
    }

    [Fact]
    public async Task HeldWordStatesThatWereLostBreakTheRecordAndSayTheyAreGone()
    {
        using var lane = new Lane(pristine);
        lane.Assess();
        await lane.TrialAndApply("motifa", output, ["motifa"]);
        lane.LoseHeldStates();

        var row = await lane.TrialAndApply("motifb", output, ["motifb"]);

        Assert.Null(row.TypeCoverage);
        Assert.Contains("typeCoverage", row.Unavailable![ProgressUnavailable.NoBase]);
        Assert.Contains("word states are gone", lane.ApplyNote);
    }

    private static double Share(GrammarProgressResponse progress, string measure) =>
        progress.Measures.Single(row => row.Id == measure).Value!.Value.GetProperty("share").GetDouble();

    // A project with six wordforms, a default Selection over them and a parser with fixed answers.
    private sealed class Lane : IDisposable
    {
        private readonly FakeParserDirectory _parser;
        private readonly Dictionary<string, Guid> _wordforms = new(StringComparer.Ordinal);

        public string Path { get; }
        public string Root { get; }

        public Lane(PristineProjectFixture pristine, bool counted = true)
        {
            using var scratch = pristine.NewScratch();
            Path = scratch.ProjectId.Path;
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            {
                foreach (var word in Words)
                    _wordforms[word] = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs)).Guid;
            });
            SeededSourceList.RegisterWords(scratch, Path, counted ? [.. Words.Select(word => word + "\t2")] : Words);
            new FwDataProjectLoader().SavePrivate(scratch);
            Root = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "coverage-root");
            Directory.CreateDirectory(Root);
            _parser = new FakeParserDirectory(System.IO.Path.Combine(Root, "parser"));
            using (var database = ProjectMotifDatabase.Open(Path))
                new NamedSelectionRepository(database).SetDefault("Default", [], Words,
                    new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null),
                    expectedRevision: null);
            // No canary, so an Affected Trial parses the affected words alone.
            Canary(0);
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(Path), Root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
        }

        private readonly Dictionary<string, string> _outcomes = new(StringComparer.Ordinal) { ["motifa"] = "complete" };
        private IReadOnlyDictionary<string, string> _screen = new Dictionary<string, string>();

        /// <summary>Words the next Trial is given by name, so it is neither Affected nor of the whole list.</summary>
        public IReadOnlyList<string>? Named { get; set; }

        public JobRecord Trial { get; private set; } = null!;

        public void Canary(int words) =>
            File.WriteAllText(System.IO.Path.ChangeExtension(Path, ".motif.toml"), $"[trial]\ncanary = {words}\n");
        public string? TrialNotice { get; private set; }

        /// <summary>How the fake parser answers <paramref name="word"/> from now on.</summary>
        public void Answer(string word, string outcome)
        {
            _outcomes[word] = outcome;
            Behave();
        }

        // The screen clears every word outside the affected ones, as a real "no" does.
        private void Screen(IReadOnlyList<string>? affected)
        {
            _screen = affected is null ? new Dictionary<string, string>()
                : Words.Except(affected).ToDictionary(word => word, _ => "no", StringComparer.Ordinal);
            Behave();
        }

        /// <summary>Whether a parsed word carries a reading, which a Trial needs to see that it was lost.</summary>
        public bool GiveReadings { get; set; }

        private void Behave() => FakeParser.BehaveBesideExecutable(_parser.Executable, new
        {
            Words = _outcomes.Select(pair => new
            {
                Word = pair.Key,
                Outcome = pair.Value,
                Analyses = GiveReadings && pair.Value == "complete" ? new[] { Reading } : null,
            }).ToArray(),
            ScreenAnswers = _screen,
        });

        private static readonly JsonElement Reading = JsonDocument.Parse(
            "{\"morphs\":[{\"form\":\"11111111-1111-1111-1111-111111111111\"," +
            "\"msa\":\"33333333-3333-3333-3333-333333333333\",\"inflType\":null,\"guessedString\":null}]}").RootElement;
        public string ApplyNote { get; private set; } = "";

        public async Task<ProgressEvent> TrialAndApply(string word, ITestOutputHelper output,
            IReadOnlyList<string>? affected = null, Action? beforeApply = null, Action? retrialAfter = null)
        {
            var pending = Put(word);
            await RunTrial(pending, affected);
            if (retrialAfter is not null)
            {
                retrialAfter();
                await RunTrial(pending, affected: null);
            }
            return ReadAndApply(pending, output, beforeApply);
        }

        private async Task RunTrial(PendingChangesSnapshot pending, IReadOnlyList<string>? affected)
        {
            Screen(affected);
            await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(Root, _parser.Executable)))
            {
                var queued = await Task.Run(() => TrialWorkflow.Enqueue(new EnqueueTrialRequest(Path, ProductVersion,
                    pending.DraftId!, Words: Named, AllWords: affected is null && Named is null), Root, _parser.Executable,
                    CancellationToken.None));
                Assert.True(queued.Succeeded, queued.Refusal?.Message);
                runner.Start(Path);
                var waited = await JobWait.WaitAsync(Path, queued.Value!.Job.JobId, null, CancellationToken.None,
                    StepBound, ProductVersion, wakeRunner: () => runner.Start(Path));
                Assert.Equal(JobStatus.Completed, waited.Value!.Status);
                using var database = ProjectMotifDatabase.Open(Path);
                Trial = new JobRepository(database).GetWithoutDryRun(queued.Value!.Job.JobId)!;
                await Wait.Bound(runner.WhenIdleAsync(), "the runner to go idle", StepBound);
            }
        }

        private ProgressEvent ReadAndApply(PendingChangesSnapshot pending, ITestOutputHelper output, Action? beforeApply)
        {
            var answer = ProposalTrialReads.Run(new ProposalTrialRequest(Path, pending.DraftId!), TestActors.Person,
                _parser.Executable);
            Assert.True(answer.Succeeded, answer.Refusal?.Message);
            using (var summary = JsonDocument.Parse(answer.Value!.Json))
                TrialNotice = summary.RootElement.TryGetProperty("coverageNotice", out var said) ? said.GetString() : null;
            beforeApply?.Invoke();
            var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(Path, pending.DraftId!,
                PendingChanges.Load(new PendingChangesRequest(Path, ProductVersion)).Value!.Revision, TestActors.Person),
                parserPath: _parser.Executable);
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            ApplyNote = applied.Value!.Receipt!.ResultNote;
            var row = Events()[^1];
            output.WriteLine(JsonSerializer.Serialize(row));
            Capture();
            return row;
        }

        public ProgressEvent ApplyWithoutTrial()
        {
            using var database = ProjectMotifDatabase.Open(Path);
            using var cache = new FwDataProjectLoader().LoadCache(Path);
            return ProgressEventFacts.ForApply(database, database.Project, CanonicalId.Mint(), 1, before: null,
                after: null, gateJobId: null, revision: null, alreadyApplied: false,
                saved: new ProgressEventFacts.AppliedProject(cache, _parser.Executable));
        }

        public void RemoveUnusedEvidence()
        {
            using var database = ProjectMotifDatabase.Open(Path);
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: false);
            AssessmentRetention.RemoveUnusedPayloads(connection, transaction);
            transaction.Commit();
        }

        public void AppendOldRow()
        {
            using var database = ProjectMotifDatabase.Open(Path);
            ProgressEventStore.TryAppend(database.OpenConnection,
                new ProgressEvent
                {
                    ProposalId = CanonicalId.Mint().Value, Outcome = "applied",
                    Delta = new ProgressGrammarCounts(1, 0, 0, 1),
                }, DateTimeOffset.UtcNow, failure => throw failure);
        }

        private PendingChangesSnapshot Put(string word) => PendingChanges.Put(new PutPendingChangeRequest(Path, ProductVersion,
            PendingChanges.Load(new PendingChangesRequest(Path, ProductVersion)).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(_wordforms[word]).Value,
                word, OriginPage: "Texts")), TestActors.Person).Value!;

        public void Discard(string word)
        {
            Put(word);
            var discarded = ProposalCommands.DiscardDraft(
                new DiscardDraftRequest(Path, ProductVersion, PendingChanges.DraftName), TestActors.Person);
            Assert.True(discarded.Succeeded, discarded.Refusal?.Message);
        }

        public void Undo()
        {
            var undone = UndoCommand.Undo(new UndoRequest(Path));
            Assert.True(undone.Succeeded, undone.Refusal?.Message);
            Capture();
        }

        private void Capture()
        {
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(Path), Root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
        }

        public string Assess(IReadOnlyList<string>? words = null, int? timeLimitMs = null, string? replaces = null,
            int? workLimit = null)
        {
            var assessed = AssessCommand.Assess(new AssessRequest(Path,
                new SelectionRequest(false, [], words ?? Words, false, null), PerWordLimitMs: timeLimitMs,
                PerWordParserWorkLimit: workLimit is { } limit ? new ParserWorkLimit(limit) : null,
                ReplaceAssessmentId: replaces, NoBackground: true), Root, _parser.Executable, null, CancellationToken.None);
            Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
            return assessed.Value!.AssessmentIds[0];
        }

        public GrammarProgressResponse Progress(ITestOutputHelper output)
        {
            var read = GrammarProgressCommand.Run(new GrammarProgressRequest(Path, Limit: 20), TestActors.Person);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            output.WriteLine(JsonSerializer.Serialize(read.Value!.Measures.Where(row => row.Id is "1" or "2" or "9")));
            return read.Value!;
        }

        public void AddSource(string id, string file, IReadOnlyList<string> words)
        {
            File.WriteAllLines(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "corpora", file),
                words.Select(word => word + "\t2"));
            using (var cache = new FwDataProjectLoader().LoadCache(Path))
            {
                SeededSourceList.AddList(cache, new SeededSourceList.Item(id, id, "", "word-list", null, null, Path: file));
                new FwDataProjectLoader().SavePrivate(cache);
            }
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(Path), Root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
        }

        public void SetWorkLimit(int limit) => File.WriteAllText(System.IO.Path.ChangeExtension(Path, ".motif.toml"),
            $"[parser]\nwork-limit = {limit}\n");

        public void ChangeParserBuild()
        {
            using var executable = new FileStream(_parser.Executable, FileMode.Append);
            executable.WriteByte(0);
        }

        public void RemoveWordList() => File.Delete(System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Path)!, "corpora", "registered-words.txt"));

        // The registered Source's path stays, and names a folder of running text where it named a file.
        public void ReadWordsFromAFolder()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "corpora", "registered-words.txt");
            File.Delete(path);
            Directory.CreateDirectory(path);
            File.WriteAllText(System.IO.Path.Combine(path, "a.txt"), string.Join(' ', Words));
        }

        private string WritingSystems => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "WritingSystemStore");

        public int? WordsListedWithoutWritingSystems()
        {
            using var database = ProjectMotifDatabase.Open(Path);
            IReadOnlyList<SourceListEntry> sources;
            using (var cache = new FwDataProjectLoader().LoadCache(Path)) sources = SourceList.Read(cache);
            Directory.Delete(WritingSystems, true);
            return GrammarCoverage.ReadList(database, database.Project, sources)?.Words.Count;
        }

        // Put back afterwards: the project itself cannot be opened with a damaged file.
        public string? ForTrialWithDamagedWritingSystems()
        {
            var held = Directory.GetFiles(WritingSystems).ToDictionary(file => file, File.ReadAllBytes);
            foreach (var file in held.Keys) File.WriteAllText(file, "not xml");
            try
            {
                using var database = ProjectMotifDatabase.Open(Path);
                return GrammarCoverage.ForTrial(database, database.Project, Trial.JobId);
            }
            finally
            {
                foreach (var (file, bytes) in held) File.WriteAllBytes(file, bytes);
            }
        }

        /// <summary>The figures a Trial job would give the grammar saved now.</summary>
        public GrammarCoverage.Outcome Compose(JobRecord job, SourceListEntry? added = null)
        {
            using var database = ProjectMotifDatabase.Open(Path);
            using var cache = new FwDataProjectLoader().LoadCache(Path);
            var trial = GrammarCoverage.TrialledOf(job)!;
            IReadOnlyList<SourceListEntry> sources = SourceList.Read(cache);
            var list = GrammarCoverage.ReadList(database, database.Project, added is null ? sources : [.. sources, added])!;
            var saved = ProposalCommands.ReadAppliedDigest(_parser.Executable, Path, "test-digest", CancellationToken.None);
            return GrammarCoverage.ForApplied(database, list, trial, saved, universe: null);
        }

        public void LoseHeldStates()
        {
            var states = Events().Select(row => row.CoverageState).OfType<string>().ToArray();
            using var database = ProjectMotifDatabase.Open(Path);
            using var connection = database.OpenConnection();
            foreach (var state in states)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM AssessmentWordPayloads WHERE Hash = unhex($state);";
                command.Parameters.AddWithValue("$state", state);
                command.ExecuteNonQuery();
            }
        }

        public IReadOnlyList<ProgressEvent> Events()
        {
            using var database = ProjectMotifDatabase.Open(Path);
            using var connection = database.OpenConnection();
            return ProgressEventStore.Read(connection, DateTimeOffset.MinValue, null);
        }

        public void Dispose() => _parser.Dispose();
    }

    private sealed class FakeParserDirectory : IDisposable
    {
        private readonly IDisposable _pin;

        public string Executable { get; }

        public FakeParserDirectory(string directory)
        {
            Executable = FakeParser.Copy(directory);
            // Each applied spelling status is one more change of grammar.
            FakeParser.WriteGrammarDigestCounting(Executable, "<SpellingStatus val=\"2\"");
            _pin = AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = Executable });
        }

        public void Dispose() => _pin.Dispose();
    }
}
