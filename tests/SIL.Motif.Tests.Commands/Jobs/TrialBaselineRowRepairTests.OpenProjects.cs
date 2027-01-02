using SIL.Motif.Contract;
using System.Text.Json;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using System.Text;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

public sealed partial class TrialBaselineRowRepairTests
{
    [Fact]
    public void NoProjectStaysLoadedWhileATrialOrAnAssessWaitsForTheParser()
    {
        var proposal = NewProposal("watched");
        var watched = new OpenProjects { FindsSlotsBusy = true };
        using var screen = AffectedSubject.Source.Set(() => new QueuedScreen(_parser));
        OpenProjects.WatchedForTests.Value = watched;

        AssessWords([Universe()[0]]);
        var trial = InCommandJobs.Trial(
            new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposal),
            new InCommandRun(_managedRoot, _parser), CancellationToken.None);

        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        Assert.Contains("affected screen", watched.Waits);
        Assert.Contains("trial after-assess", watched.Waits);
        Assert.Empty(watched.Held);
    }

    [Fact]
    public void TheSetHoldsTheMarkedWordsAndCountsTheWordsWithNoBaselineParse()
    {
        var universe = Universe();
        var (marked, unparsed) = (universe[0], universe[1]);
        AssessWords([.. universe.Where(word => word != unparsed)]);
        var proposal = NewProposal("marks");
        using var screen = AffectedSubject.Source.Set(() => new AllNoSource(marked));

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath,
            Path.GetFileNameWithoutExtension(_fwDataPath));
        var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        using var budget = AffectedBudget.Resolve(null, null);
        var run = AffectedRunner.Compute(database, project, baseline, proposal, [], null, budget,
            parseLeaseHeld: false, requireBaselineRows: true, CancellationToken.None);

        Assert.True(run.Succeeded, run.Refusal?.Message);
        Assert.Equal([marked], run.Value!.Set.Rows.Select(row => row.Form));
        Assert.Equal([unparsed], run.Value.Set.NoRowForms!);
    }

    [Fact]
    public void CheckHoldsNoProjectWhileItWaitsAndAnswersAsItDoesWithoutWaiting()
    {
        var proposal = NewProposal("checked");
        var request = new CheckRequest(_fwDataPath, proposal, ["gamma", "delta"], ["kappa"]);
        // Slots no other test holds, so only FindsSlotsBusy decides whether a run waits.
        using var invoker = new PanGlossInvoker(_parser,
            new MachinePanGlossQueue(MachineScope.PanGlossSlots("check-" + Guid.NewGuid().ToString("N"))));
        var free = new OpenProjects();
        OpenProjects.WatchedForTests.Value = free;
        CommandOutcome<CheckResponse> unhurried;
        using (CheckBeforeCache.TestRoot.Set(Path.Combine(_managedRoot, "check-before-free")))
            unhurried = CheckCommand.Run(request, _parser, CancellationToken.None, invoker);
        var busy = new OpenProjects { FindsSlotsBusy = true };
        OpenProjects.WatchedForTests.Value = busy;
        CommandOutcome<CheckResponse> waited;
        using (CheckBeforeCache.TestRoot.Set(Path.Combine(_managedRoot, "check-before-busy")))
            waited = CheckCommand.Run(request, _parser, CancellationToken.None, invoker);

        Assert.True(unhurried.Succeeded, unhurried.Refusal?.Message);
        Assert.True(waited.Succeeded, waited.Refusal?.Message);
        Assert.Equal(["check", "check"], busy.Waits);
        Assert.Empty(busy.Held);
        // Unhurried loads the copy and the before-side read for AffectedMarks; each wait adds one load.
        Assert.Equal(2, free.Loads);
        Assert.Equal(4, busy.Loads);
        static string Answer(CheckResponse response) => JsonSerializer.Serialize(
            response with { Seconds = 0, MegabytesWritten = null, ParserWarnings = [], Phases = null },
            MotifJson.CreateOptions());
        Assert.Equal(Answer(unhurried.Value!), Answer(waited.Value!));
    }

    [Fact]
    public void QueryParseHoldsNoProjectWhileItsParserRuns()
    {
        AddSources(["gamma", "delta"]);
        Universe();
        // Its parser runs take no slot, so there is no wait; the parse itself is what runs long.
        var watched = new OpenProjects();
        OpenProjects.WatchedForTests.Value = watched;

        var queried = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(null, Where: "form exists", GrammarPath: CurrentBaselineFile(), ProjectPath: _fwDataPath) { ReadParse = true },
            TestActors.Person, _parser, CancellationToken.None,
            cacheRoot: Path.Combine(_managedRoot, "parse-cache"));

        Assert.True(queried.Succeeded, queried.Refusal?.Message);
        Assert.Contains("realizes-batch", watched.Waits);
        Assert.Empty(watched.Held);
    }

    private string CurrentBaselineFile()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath,
            Path.GetFileNameWithoutExtension(_fwDataPath));
        return new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrent(ProjectWorkspaceKey.Compute(project))!.FwDataPath;
    }

    // Stands for the screen, and waits for a parser slot as it does.
    private sealed class QueuedScreen(string parser) : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            using var purpose = PanGlossSlotWait.BeginPreservingDeadline("affected screen", input.Project ?? "");
            PanGlossGrammarDigest.ReadAsync(parser, input.AfterPath, "affected screen", cancellationToken)
                .GetAwaiter().GetResult();
            return new([.. input.Words.Select(word => new MarkedWord(word, "maybe", [], null))], [], null,
                MarkedScreenSource.Name, 0.1);
        }
    }
}
