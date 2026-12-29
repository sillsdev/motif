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
        var watched = new OpenProjects();
        using var screen = AffectedSubject.Source.Set(() => new QueuedScreen(_parser));
        OpenProjects.WatchedForTests.Value = watched;

        AssessWords([Universe()[0]]);
        var trial = InCommandJobs.Trial(
            new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposal),
            new InCommandRun(_managedRoot, _parser), BaselineMode.Required, CancellationToken.None);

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
