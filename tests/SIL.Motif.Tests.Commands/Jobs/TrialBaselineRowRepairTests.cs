using System.Text;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial measures the words whose saved Baseline parses are gone, and never passes with any left unmeasured.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed partial class TrialBaselineRowRepairTests
    : IDisposable, IClassFixture<TrialBaselineRowRepairTests.SeededCorpus>
{
    private readonly SeededCorpus _shared;
    private readonly string _fwDataPath;
    private readonly string _managedRoot;
    private readonly string _parser;
    private readonly SeededProject _seed;
    private readonly IDisposable _screen;

    public TrialBaselineRowRepairTests(SeededCorpus shared)
    {
        _shared = shared;
        shared.Restore();
        (_fwDataPath, _managedRoot, _parser, _seed) = (shared.FwDataPath, shared.ManagedRoot, shared.Parser, shared.Seed);
        _screen = AffectedSubject.Source.Set(() => new AllNoSource());
    }

    public void Dispose() => _screen.Dispose();

    /// <summary>
    /// One seeded project, its default Selection and a fake parser. Each test starts from the saved project folder and
    /// managed root; process memory and other files carry over.
    /// </summary>
    public sealed class SeededCorpus : IDisposable
    {
        private readonly SavedStates _states;

        public SeededCorpus(PristineProjectFixture pristine)
        {
            Guid textId;
            using (var cache = pristine.NewScratch())
            {
                Seed = pristine.Seed;
                textId = SeededProject.SeedText(cache, Seed).TextId;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    foreach (var form in new[] { "gamma", "delta", "kappa" })
                        cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                            TsStringUtils.MakeString(form, cache.DefaultVernWs));
                });
                // A Trial needs a registered corpus; a word the Texts already hold leaves the universe as it was.
                SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, "gamma");
                new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
                FwDataPath = cache.ProjectId.Path;
            }
            File.WriteAllText(Path.ChangeExtension(FwDataPath, ".motif.toml"), "[trial]\ncanary = 0\n");
            var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(FwDataPath, "Default", [textId], [],
                SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null));
            Assert.True(saved.Succeeded, saved.Refusal?.Message);
            Parser = FakeParser.CopyRecordingInvocations(Path.Combine(ManagedRoot, "parser"));
            _states = new SavedStates(Path.GetDirectoryName(FwDataPath)!, ManagedRoot);
        }

        internal string FwDataPath { get; }

        internal string ManagedRoot { get; } = MachineScope.UniqueScratch("motif-row-repair-");

        internal string Parser { get; }

        internal SeededProject Seed { get; }

        /// <summary>Puts the project and managed root back as they were seeded.</summary>
        internal void Restore() => _states.Restore("seeded", () => true);

        /// <summary>The state <paramref name="build"/> leaves when run straight after <see cref="Restore"/>.</summary>
        internal T Continue<T>(string name, Func<T> build) where T : notnull => _states.Continue(name, build);

        public void Dispose()
        {
            _states.Dispose();
            try { if (Directory.Exists(ManagedRoot)) Directory.Delete(ManagedRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // The words of the project, with a Baseline captured and only the first of them parsed on it.
    private IReadOnlyList<string> AssessedFirstWord() => _shared.Continue("first word assessed", () =>
    {
        var universe = Universe();
        AssessWords([universe[0]]);
        return universe;
    });

    private sealed class AllNoSource(params string[] maybe) : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            new([.. input.Words.Select(word => new MarkedWord(word, maybe.Contains(word) ? "maybe" : "no", [], null))], [], null,
                MarkedScreenSource.Name, 0.1);
    }

    [Fact]
    public void ATrialParsesTheWordsWhoseBaselineRowsAreGoneAndTheNextTrialFindsThem()
    {
        var universe = AssessedFirstWord();

        var firstProposal = NewProposal("first");
        Assert.Equal(universe.Count - 1, QueriedNoBaselineRow(firstProposal));

        var first = Enqueue(firstProposal);

        Assert.Equal(0, QueriedNoBaselineRow(firstProposal));

        Assert.Equal(0, first.NoBaselineRow);
        // The wider repair run pushes the one-word run out of retention, so its word is parsed too.
        Assert.Equal(universe.Count, first.RepairedBaselineRows);

        // A later standalone run must not evict the repaired rows.
        AssessWords([universe[0]]);
        var saved = StandaloneAssessments();

        var second = Enqueue(NewProposal("second"));

        Assert.Equal(0, second.NoBaselineRow);
        Assert.Equal(0, second.RepairedBaselineRows);
        var repeated = StandaloneAssessments().Except(saved).SelectMany(WordsOf).Intersect(universe.Skip(1)).ToArray();
        Assert.Empty(repeated);
    }

    [Fact]
    public void AStoreWithNoBaselineRowsStillMeasuresTheWholeCorpus()
    {
        var affected = Enqueue(NewProposal("none"));

        Assert.Equal(TrialUniverse.WholeCorpus, affected.Universe);
        Assert.Equal("baseline-rows-missing", affected.WholeCorpusReason);
        Assert.Equal(0, affected.NoBaselineRow);
        Assert.Equal(0, affected.RepairedBaselineRows);
    }

    [Fact]
    public async Task ARepairThatFailsLeavesApplyRefusingWhateverNewerTrialDidNotMeasureTheCorpus()
    {
        var universe = AssessedFirstWord();
        var proposalId = NewProposal("broken");
        using var failing = SIL.Motif.Commands.Review.TrialAffectedFreeze.RepairOverride.Set(_ => FailedRepair);
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.Finalize(new FinalizeRequest(_fwDataPath, version, "broken"), TestActors.Person).Succeeded);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_managedRoot));

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, version, proposalId, NoBackground: true),
            _managedRoot, _parser, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        Assert.Equal(universe.Count - 1, trial.Value!.Affected!.NoBaselineRow);
        Assert.Equal(0, trial.Value.Affected.RepairedBaselineRows);
        runner.Start(_fwDataPath);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(_fwDataPath, trial.Value.Job.JobId, version,
            TimeSpan.FromMinutes(5)), () => runner.Start(_fwDataPath));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);

        var read = SIL.Motif.Commands.Review.TrialReviewReads.ReadJobAfterWait(_fwDataPath, version, proposalId,
            trial.Value.Job.JobId, TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var available = Assert.IsType<AvailableTrialResult>(read.Value);
        Assert.Equal(TrialGateState.Unmeasured, available.Gate!.State);
        Assert.Contains("no saved Baseline parse", available.Gate.Reason);

        var dry = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, version, proposalId));
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        runner.Start(_fwDataPath);
        var measured = JobCommands.WaitForDryRun(new WaitForDryRunRequest(_fwDataPath, version, proposalId, dry.Value!.JobId,
            TimeSpan.FromMinutes(2)));
        Assert.True(measured.Succeeded, measured.Refusal?.Message);

        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, version, proposalId, TestActors.Person, Force: true));

        Assert.Equal(RefusalCodes.ApplyUnmeasuredWords, applied.Refusal?.Code);
        Assert.Contains("motif assess ", applied.Refusal!.Message);
        Assert.Contains("--all-wordforms --no-background", applied.Refusal.Message);
        Assert.Contains("motif trial --project", applied.Refusal.Message);

        void StillRefuses(string newer)
        {
            var again = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, version, proposalId, TestActors.Person, Force: true));
            Assert.True(again.Refusal?.Code == RefusalCodes.ApplyUnmeasuredWords,
                $"after a newer {newer} Trial: {again.Refusal?.Code ?? "Apply succeeded"}");
        }

        var request = new EnqueueTrialRequest(_fwDataPath, version, proposalId, NoBackground: true);
        RunTrial(runner, request with { Words = [universe[0]] });
        StillRefuses("chosen-words");
        await runner.DisposeAsync();
        foreach (var how in new[] { "failed", "cancelled" })
        {
            var queued = TrialWorkflow.Enqueue(request, _managedRoot, _parser, CancellationToken.None);
            Assert.True(queued.Succeeded, how + ": " + queued.Refusal?.Message);
            StillRefuses("queued");
            EndJob(queued.Value!.Job.JobId, how);
            StillRefuses(how);
        }
    }

    [Fact]
    public void AProjectSavedDuringTheScreenIsNotParsedOnItsNewBaseline()
    {
        var universe = AssessedFirstWord();
        var request = new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, NewProposal("saved"));
        var (screenedToken, _) = CurrentBaseline();

        var frozen = SIL.Motif.Commands.Review.TrialAffectedFreeze.Freeze(request, null, _parser, CancellationToken.None,
            (words, limits, screened) =>
            {
                File.SetLastWriteTimeUtc(_fwDataPath, File.GetLastWriteTimeUtc(_fwDataPath).AddSeconds(5));
                return TrialBaselines.MeasureMissingRows(request, words, _managedRoot, _parser, limits, null, screened, false,
                    CancellationToken.None);
            });

        Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
        var affected = frozen.Value!.Affected!;
        Assert.Equal(screenedToken, CurrentBaseline().Token);

        Assert.Equal(universe.Count - 1, affected.NoBaselineRow);
        Assert.Equal(0, affected.RepairedBaselineRows);
        Assert.Contains("project changed", affected.UnmeasuredReason);
        Assert.Contains("Run the Trial again", affected.UnmeasuredReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APartlySuccessfulRepairCountsTheWordStillUnmeasured(bool fails)
    {
        const string word = "\u015fana";
        var dropped = AffectedSet.Normalize(word);
        var universe = _shared.Continue("added word, one other assessed", () =>
        {
            AddWordform(word);
            var words = Universe();
            AssessWords([words.First(other => other != dropped)]);
            return words;
        });
        var passes = 0;
        using var partial = SIL.Motif.Commands.Review.TrialAffectedFreeze.RepairOverride.Set(repair => (words, limits, screened) =>
        {
            var rest = words.Where(other => other != dropped).DefaultIfEmpty(universe.First(other => other != dropped)).ToArray();
            var parsed = repair(rest, limits, screened);
            return fails && ++passes > 1 ? FailedRepair(words, limits, screened) : parsed;
        });

        var affected = Enqueue(NewProposal("partial"));

        Assert.Equal(1, affected.NoBaselineRow);
        Assert.Equal(universe.Count - 1, affected.RepairedBaselineRows);
        // A repair that failed leaves assessing the words as the remedy; one that returned no row for a word does not.
        if (fails)
        {
            Assert.Null(affected.UnmeasuredReason);
            return;
        }
        Assert.Contains("another parse cannot measure them", affected.UnmeasuredReason);
        // The word is named composed, however its wordform stores it.
        Assert.Contains("(first: " + word.Normalize(NormalizationForm.FormC) + ")", affected.UnmeasuredReason, StringComparison.Ordinal);
    }

    [Fact]
    public void ACancelledRepairQueuesNoTrial()
    {
        var universe = AssessedFirstWord();
        var proposalId = NewProposal("cancelled");
        using var cancelling = SIL.Motif.Commands.Review.TrialAffectedFreeze.RepairOverride.Set(_ => (_, _, _) =>
            CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                "assessment.cancelled", FailureReason.Cancelled, "Cancelled.")));

        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposalId),
            _managedRoot, _parser, CancellationToken.None);

        Assert.Equal("assessment.cancelled", queued.Refusal?.Code);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        Assert.Empty(new JobRepository(database).ListTrialListings(ProjectWorkspaceKey.Compute(project)));
    }

    [Fact]
    public void WordsOfAnotherWritingSystemAreRepairedUnderTheirOwnSpelling()
    {
        AddSecondWritingSystemSource("scriptonly", "epsilonta");
        var universe = Universe();
        AssessWords([universe[0]]);

        var affected = Enqueue(NewProposal("scripts"));

        Assert.Equal(universe.Count + 2, affected.UniverseWords);
        Assert.Equal(0, affected.NoBaselineRow);
        Assert.Equal(universe.Count + 2, affected.RepairedBaselineRows);
    }

    [Fact]
    public void ARepairHoldsNoBaselineCopyOrRunFolderAndItsRowsStillAnswer()
    {
        var universe = Universe();
        var (token, copy) = CurrentBaseline();
        var request = new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, NewProposal("swept"));
        var repaired = TrialBaselines.MeasureMissingRows(request, universe, _managedRoot, _parser, null, null, token, false,
            CancellationToken.None);
        Assert.True(repaired.Succeeded, repaired.Refusal?.Message);
        Assert.False(Directory.Exists(Path.Combine(_managedRoot, "assessment-runs", repaired.Value!.InvocationId!)),
            "the repair's run folder is gone once its rows are saved");

        AddWordform("lambda");
        var current = Universe();
        MachineDatabase.Open(_managedRoot).Dispose();
        UserDataSweep.SweepAfterRelease(_managedRoot, Path.ChangeExtension(_fwDataPath, ".motif.db"), TimeSpan.Zero,
            CancellationToken.None);
        Assert.False(Directory.Exists(copy), "nothing holds the Baseline copy the repair parsed on");

        var affected = Enqueue(NewProposal("after"));

        Assert.Equal(0, affected.NoBaselineRow);
        Assert.Equal(current.Count - universe.Count, affected.RepairedBaselineRows);
    }

    // S with cedilla, a with acute and the Tamil vowel sign O each decompose in NFD.
    private static readonly string[] Composed = ["\u015fana", "k\u00e1pa", "\u0b95\u0bca"];

    [Fact]
    public async Task WordsWithComposedLettersAreRepairedGatedAndNotParsedAgain()
    {
        foreach (var form in Composed) AddWordform(form);
        var universe = Universe();
        var keys = Composed.Select(AffectedSet.Normalize).ToArray();
        Assert.All(keys, key => Assert.Contains(key, universe));
        Assert.All(Composed, form => Assert.NotEqual(form, AffectedSet.Normalize(form)));
        AssessWords([universe.First(word => !keys.Contains(word))]);
        // One composed word is in the set by the screen; the others need their saved rows.
        using var screen = AffectedSubject.Source.Set(() => new AllNoSource(keys[1]));
        var version = MotifProductVersion.CurrentText;
        var proposalId = NewProposal("composed");
        Assert.True(ProposalCommands.Finalize(new FinalizeRequest(_fwDataPath, version, "composed"), TestActors.Person).Succeeded);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_managedRoot));

        var (first, gate) = RunTrialToGate(runner, proposalId);

        Assert.Equal(0, first.NoBaselineRow);
        // The word the screen keeps in the set needs no saved row.
        Assert.Equal(universe.Count - 1, first.RepairedBaselineRows);
        Assert.Equal(1, first.Count);
        Assert.True(gate.State == TrialGateState.Green, gate.State + ": " + gate.Reason);

        var saved = StandaloneAssessments();
        var (second, secondGate) = RunTrialToGate(runner, proposalId);

        Assert.Equal(0, second.NoBaselineRow);
        Assert.Equal(0, second.RepairedBaselineRows);
        Assert.Equal(TrialGateState.Green, secondGate.State);
        var parsedAgain = StandaloneAssessments().Except(saved).SelectMany(WordsOf).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(keys[0], parsedAgain);
        Assert.DoesNotContain(keys[2], parsedAgain);
    }

    [Fact]
    public void AWordSpelledComposedInOneSourceAndDecomposedInAnotherIsOneWord()
    {
        const string inTextAndSource = "\u015fana";
        const string inTwoSources = "k\u00e1pa";
        AddWordform(inTextAndSource);
        AddSources([inTextAndSource.Normalize(NormalizationForm.FormC), inTwoSources.Normalize(NormalizationForm.FormC)],
            [inTwoSources.Normalize(NormalizationForm.FormD)]);
        var universe = Universe();
        AssessWords([universe.First(word => word != AffectedSet.Normalize(inTextAndSource))]);

        var affected = Enqueue(NewProposal("spellings"));

        Assert.Equal(universe.Count + 1, affected.UniverseWords);
        Assert.Equal(0, affected.NoBaselineRow);
        Assert.Equal(universe.Count + 1, affected.RepairedBaselineRows);
    }

    [Fact]
    public void AComposedWordOnlyAnExcludedTextHoldsIsStillLeftOut()
    {
        const string excluded = "\u015fana";
        const string held = "k\u00e1pa";
        var extra = Guid.Empty;
        Edit(cache => { }, cache =>
        {
            extra = SeededProject.SeedExtraText(cache, "Extra Text", excluded);
            SeededProject.SeedExtraText(cache, "Kept Text", held);
        });
        var current = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(_fwDataPath));
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_fwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), current.Value!.Selection!.Revision) { ExcludedTextIds = [extra] });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var universe = Universe();
        var (left, kept) = (AffectedSet.Normalize(excluded), AffectedSet.Normalize(held));
        Assert.Contains(left, universe);
        AssessWords([universe.First(word => word != left && word != kept)]);

        var affected = Enqueue(NewProposal("excluded"));

        Assert.Equal(0, affected.NoBaselineRow);
        var parsed = StandaloneAssessments().SelectMany(WordsOf).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(kept, parsed);
        Assert.DoesNotContain(left, parsed);
        Assert.Equal(affected.UniverseWords, affected.RepairedBaselineRows);
    }

    [Fact]
    public async Task AStoppedBaselineRowRepairResumes()
    {
        var universe = AssessedFirstWord();
        var missing = universe.Skip(1).ToArray();
        Assert.True(missing.Length >= 2, "Need at least two missing words to stop partway.");

        var release = Path.Combine(_managedRoot, "repair-stop-release");
        var wordsLog = Path.Combine(_managedRoot, "repair-words.log");
        var resumeFolder = MotifDataPaths.ParseResume(Path.ChangeExtension(_fwDataPath, ".motif.db"));
        var savedBefore = StandaloneAssessments();
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true,
            holdEachWordUntil = release,
            batchWordsLogPath = wordsLog,
            words = missing.Select((word, index) => new { word, outcome = "no-analysis", elapsedMs = 10 + index }).ToArray(),
        });

        using var stop = new CancellationTokenSource();
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var firstProposal = NewProposal("repair-stopped");
            var firstRun = Task.Run(() => TrialWorkflow.Enqueue(
                new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, firstProposal),
                _managedRoot, _parser, CancellationToken.None));
            // Let word 0 finish and wait for its row in out.tsv, then trigger the time-limit stop.
            File.WriteAllText(release + ".0", string.Empty);
            await Wait.ForAsync(() => firstRun.IsCompleted || HasRepairRow(missing[0]), TimeSpan.FromSeconds(60));
            stop.Cancel();
            var first = await Wait.Bound(firstRun, "the first Trial with a budget-stopped repair to be refused", TimeSpan.FromSeconds(60));

            // The stop leaves the Baseline side with no result, so no Trial starts; the finished word is kept.
            Assert.StartsWith("Trial not started: no usable Baseline.", first.Refusal?.Message);
            Assert.Equal(savedBefore, StandaloneAssessments());
            Assert.True(Directory.Exists(resumeFolder));
            Assert.Single(Directory.GetFiles(resumeFolder, "*.jsonl.gz"));

            // Second Trial runs without the budget stop: must parse ONLY the remaining missing words.
            AssessCommand.BudgetStopForTests.Value = null;
            File.WriteAllLines(wordsLog, []);
            FakeParser.BehaveBesideExecutable(_parser, new
            {
                batchWordsLogPath = wordsLog,
                words = missing.Select((word, index) => new { word, outcome = "no-analysis", elapsedMs = 999 + index }).ToArray(),
            });

            var secondProposal = NewProposal("repair-resumed");
            var secondAffected = Enqueue(secondProposal);

            Assert.Equal(0, secondAffected.NoBaselineRow);
            Assert.True(secondAffected.RepairedBaselineRows >= missing.Length);
            var batchLines = File.ReadAllLines(wordsLog).Where(line => line.Length > 0).ToArray();
            var firstBatchWords = batchLines[0].Split(',', StringSplitOptions.RemoveEmptyEntries);
            Assert.DoesNotContain(missing[0], firstBatchWords);
            Assert.Equal(missing.Skip(1), firstBatchWords);
            Assert.False(Directory.Exists(resumeFolder));

            // Confirm the resumed word kept its elapsed time from the stopped repair attempt.
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var assessments = new AssessmentRepository(database);
            var repaired = assessments.ListRecentBaselineHeaders(AssessmentKinds.Coverage, 20)
                .Select(header => assessments.Get(header.AssessmentId))
                .First(record => record.Selection.Name == AssessmentRetention.BaselineRowRepairSelection &&
                    record.Words!.Any(word => word.Word == missing[0]));
            Assert.Equal(10, repaired.Words!.Single(word => word.Word == missing[0]).ElapsedMs);
            Assert.Equal(1, repaired.Invocation!.ResumedWords);
        }
        finally
        {
            AssessCommand.BudgetStopForTests.Value = null;
            for (var index = 0; index < missing.Length; index++)
                File.WriteAllText(release + "." + index, string.Empty);
        }
    }

    private bool HasRepairRow(string word)
    {
        var runs = Path.Combine(_managedRoot, MotifDataPaths.AssessmentRunsFolder);
        if (!Directory.Exists(runs)) return false;
        foreach (var path in Directory.EnumerateFiles(runs, "out.tsv", SearchOption.AllDirectories))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                if (reader.ReadToEnd().Contains($"0\t{word}\t", StringComparison.Ordinal))
                    return true;
            }
            catch (IOException) { }
        }
        return false;
    }

    [Fact]
    public void TheRepairSelectionNameIsReserved()
    {
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_fwDataPath, "baseline-row-repair", [],
            ["gamma"], SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null));

        Assert.Equal(RefusalCodes.SelectionInvalid, saved.Refusal?.Code);
        Assert.Contains("reserved", saved.Refusal!.Message);
    }

    private (TrialAffected Affected, TrialGate Gate) RunTrialToGate(InProcessRunnerLauncher runner, string proposalId)
    {
        var version = MotifProductVersion.CurrentText;
        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, version, proposalId, NoBackground: true),
            _managedRoot, _parser, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        runner.Start(_fwDataPath);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(_fwDataPath, trial.Value!.Job.JobId, version,
            TimeSpan.FromMinutes(5)), () => runner.Start(_fwDataPath));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);
        var read = SIL.Motif.Commands.Review.TrialReviewReads.ReadJobAfterWait(_fwDataPath, version, proposalId,
            trial.Value.Job.JobId, TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return (trial.Value.Affected!, Assert.IsType<AvailableTrialResult>(read.Value).Gate!);
    }

    // One word-list Source per list of spellings.
    private void AddSources(params string[][] lists)
    {
        Edit(cache => { }, cache => SIL.Motif.Tests.Scripture.SeededSourceList.AddList(cache, lists.Select((_, i) =>
            new SIL.Motif.Tests.Scripture.SeededSourceList.Item("W" + i, "W" + i, "", "word-list", null, null, "words" + i + ".tsv"))
            .ToArray()));
        var corpora = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "corpora");
        Directory.CreateDirectory(corpora);
        for (var i = 0; i < lists.Length; i++)
            File.WriteAllText(Path.Combine(corpora, "words" + i + ".tsv"),
                "form\tcount\n" + string.Concat(lists[i].Select(form => form + "\t1\n")));
    }

    private static CommandOutcome<AssessCommandResponse> FailedRepair(IReadOnlyList<string> words, TrialLimits? limits,
        BaselineToken screened) =>
        CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
            RefusalCodes.AssessParserUnavailable, FailureReason.Refused, "The parser broke."));

    private void RunTrial(InProcessRunnerLauncher runner, EnqueueTrialRequest request)
    {
        var trial = TrialWorkflow.Enqueue(request, _managedRoot, _parser, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        runner.Start(_fwDataPath);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(_fwDataPath, trial.Value!.Job.JobId, request.ProductVersion,
            TimeSpan.FromMinutes(5)), () => runner.Start(_fwDataPath));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);
    }

    private void DryRunOf(InProcessRunnerLauncher runner, string proposalId)
    {
        var version = MotifProductVersion.CurrentText;
        var dry = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, version, proposalId));
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        runner.Start(_fwDataPath);
        var measured = JobCommands.WaitForDryRun(new WaitForDryRunRequest(_fwDataPath, version, proposalId, dry.Value!.JobId,
            TimeSpan.FromMinutes(2)));
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
    }

    private void EndJob(string jobId, string how)
    {
        if (how == "cancelled")
        {
            var cancelled = JobCommands.Cancel(new CancelJobRequest(_fwDataPath, jobId, MotifProductVersion.CurrentText));
            Assert.True(cancelled.Succeeded, cancelled.Refusal?.Message);
        }
        else
        {
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var jobs = new JobRepository(database);
            jobs.Transition(jobId, JobStatus.Running);
            jobs.Transition(jobId, JobStatus.Failed);
        }
    }

    private (BaselineToken Token, string Directory) CurrentBaseline()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        return (baseline.Token, baseline.RootDirectory);
    }

    private void Edit(Action<LcmCache> edit, Action<LcmCache>? afterwards = null)
    {
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var lease = SIL.Motif.Host.LcmUtils.ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = loader.LoadCacheForWrite(_fwDataPath, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => edit(cache));
        afterwards?.Invoke(cache);
        loader.Save(cache);
    }

    private void AddWordform(string form) => Edit(cache => cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
        TsStringUtils.MakeString(form, cache.DefaultVernWs)));

    // Two wordforms, one spelled only in a second writing system, and a Source listing the second spellings.
    private void AddSecondWritingSystemSource(string onlySecond, string alsoDefault)
    {
        Edit(cache =>
        {
            var services = cache.ServiceLocator;
            services.WritingSystemManager.GetOrSet("ta", out var second);
            services.WritingSystems.VernacularWritingSystems.Add(second);
            services.WritingSystems.CurrentVernacularWritingSystems.Add(second);
            var wordforms = services.GetInstance<IWfiWordformFactory>();
            wordforms.Create(TsStringUtils.MakeString(onlySecond, second.Handle));
            wordforms.Create(TsStringUtils.MakeString("epsilon", cache.DefaultVernWs))
                .Form.set_String(second.Handle, TsStringUtils.MakeString(alsoDefault, second.Handle));
        }, cache => SIL.Motif.Tests.Scripture.SeededSourceList.AddList(cache,
            new SIL.Motif.Tests.Scripture.SeededSourceList.Item("W1", "W1", "", "word-list", null, null, "words.tsv")));
        var corpora = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "corpora");
        Directory.CreateDirectory(corpora);
        File.WriteAllText(Path.Combine(corpora, "words.tsv"), "form\tcount\n" + onlySecond + "\t1\n" + alsoDefault + "\t1\n");
    }

    private int QueriedNoBaselineRow(string proposalId)
    {
        var answer = SIL.Motif.Commands.Queries.Subjects.SubjectQueryCommand.Run(
            new SubjectQueryRequest(_fwDataPath, "affected", At: proposalId), TestActors.Person);
        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        return (int)answer.Value!["affected"]!["noBaselineRow"]!;
    }

    private string NewProposal(string name)
    {
        var version = MotifProductVersion.CurrentText;
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, version, name, name), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
            _fwDataPath, version, name, CanonicalId.FromGuid(_seed.FirstEntryId).Value), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        DraftRationale.Author(_fwDataPath, name, name, "Why " + name + " is right.");
        return created.Value!.ProposalId;
    }

    private TrialAffected Enqueue(string proposalId)
    {
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposalId),
            _managedRoot, _parser, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        return queued.Value!.Affected!;
    }

    private IReadOnlyList<string> Universe()
    {
        Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(_fwDataPath), _managedRoot).Succeeded);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        using var cache = SIL.Motif.Host.Baselines.BaselineReadCache.Open(baseline.FwDataPath);
        var words = AffectedSet.UniverseOf(SIL.Motif.Host.Corpus.LcmWordformCorpus.ExtractForms(cache.Cache), [])
            .Select(word => word.Form).ToArray();
        Assert.True(words.Length > 2, "The seeded Text needs several words for some rows to be missing.");
        return words;
    }

    private void AssessWords(IReadOnlyList<string> words)
    {
        var assessed = TrialBaselines.Assess(_fwDataPath, words, _managedRoot, _parser, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
    }

    private IReadOnlyList<string> StandaloneAssessments()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return [.. new AssessmentRepository(database).ListRecentBaselineHeaders(AssessmentKinds.Coverage, 100).Select(item => item.AssessmentId)];
    }

    private IEnumerable<string> WordsOf(string assessmentId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return [.. new AssessmentRepository(database).Get(assessmentId).Words!.Select(word => AffectedSet.Normalize(word.Word))];
    }
}
