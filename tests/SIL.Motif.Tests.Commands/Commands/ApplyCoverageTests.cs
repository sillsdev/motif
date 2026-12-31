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
using SIL.Motif.Tests.Scripture;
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
    public async Task ApplyOfAPartialTrialWithNoEarlierMeasurementRecordsNoCoverage()
    {
        using var lane = new Lane(pristine);

        var row = await lane.TrialAndApply("motifa", output, ["motifa"]);

        Assert.StartsWith("Its Apply will record no coverage", lane.TrialNotice);
        Assert.Contains("motif assess", lane.TrialNotice);
        Assert.Contains("This Apply recorded no coverage", lane.ApplyNote);
        Assert.Null(row.TypeCoverage);
        Assert.Null(row.Coverage);
        Assert.Contains("typeCoverage", row.Unavailable![ProgressUnavailable.NoBase]);
        Assert.NotNull(row.StructureDebt);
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

    private static double Share(GrammarProgressResponse progress, string measure) =>
        progress.Measures.Single(row => row.Id == measure).Value!.Value.GetProperty("share").GetDouble();

    // A project with six wordforms, a default Selection over them and a parser with fixed answers.
    private sealed class Lane : IDisposable
    {
        private readonly FakeParserDirectory _parser;
        private readonly Dictionary<string, Guid> _wordforms = new(StringComparer.Ordinal);

        public string Path { get; }
        public string Root { get; }

        public Lane(PristineProjectFixture pristine)
        {
            using var scratch = pristine.NewScratch();
            Path = scratch.ProjectId.Path;
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            {
                foreach (var word in Words)
                    _wordforms[word] = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs)).Guid;
            });
            SeededSourceList.RegisterWords(scratch, Path, Words);
            new FwDataProjectLoader().SavePrivate(scratch);
            Root = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "coverage-root");
            Directory.CreateDirectory(Root);
            _parser = new FakeParserDirectory(System.IO.Path.Combine(Root, "parser"));
            using (var database = ProjectMotifDatabase.Open(Path))
                new NamedSelectionRepository(database).SetDefault("Default", [], Words,
                    new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null),
                    expectedRevision: null);
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(Path), Root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
        }

        public string? TrialNotice { get; private set; }
        public string ApplyNote { get; private set; } = "";

        public async Task<ProgressEvent> TrialAndApply(string word, ITestOutputHelper output,
            IReadOnlyList<string>? trialWords = null, Action? beforeApply = null)
        {
            var pending = Put(word);
            await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(Root, _parser.Executable)))
            {
                var queued = await Task.Run(() => TrialWorkflow.Enqueue(new EnqueueTrialRequest(Path, ProductVersion,
                    pending.DraftId!, Words: trialWords, AllWords: trialWords is null), Root, _parser.Executable,
                    CancellationToken.None));
                Assert.True(queued.Succeeded, queued.Refusal?.Message);
                runner.Start(Path);
                var waited = await JobWait.WaitAsync(Path, queued.Value!.Job.JobId, null, CancellationToken.None,
                    StepBound, ProductVersion, wakeRunner: () => runner.Start(Path));
                Assert.Equal(JobStatus.Completed, waited.Value!.Status);
                await Wait.Bound(runner.WhenIdleAsync(), "the runner to go idle", StepBound);
            }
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

        public void Assess()
        {
            var assessed = AssessCommand.Assess(new AssessRequest(Path, new SelectionRequest(false, [], Words, false, null),
                NoBackground: true), Root, _parser.Executable, null, CancellationToken.None);
            Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        }

        public GrammarProgressResponse Progress(ITestOutputHelper output)
        {
            var read = GrammarProgressCommand.Run(new GrammarProgressRequest(Path), TestActors.Person);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            output.WriteLine(JsonSerializer.Serialize(read.Value!.Measures.Where(row => row.Id is "1" or "2" or "9")));
            return read.Value!;
        }

        public void ChangeParserBuild()
        {
            using var executable = new FileStream(_parser.Executable, FileMode.Append);
            executable.WriteByte(0);
        }

        public void RemoveWordList() => File.Delete(System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Path)!, "corpora", "registered-words.txt"));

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
