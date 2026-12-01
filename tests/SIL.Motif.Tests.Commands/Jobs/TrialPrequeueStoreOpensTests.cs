using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialPrequeueStoreOpensTests : IDisposable
{
    private static readonly string ProductVersion = MotifProductVersion.CurrentText;
    private readonly WalkthroughProject _project;
    private readonly string _parser;

    public TrialPrequeueStoreOpensTests(PristineProjectFixture pristine)
    {
        _project = new WalkthroughProject(pristine);
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
    }

    public void Dispose() => _project.Dispose();

    [Fact]
    public void OneTrialEnqueueOpensTheProjectStoreOnceAndSaysSoInItsPrequeuePhase()
    {
        var created = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, ProductVersion, "opens", null));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_project.FwDataPath, ProductVersion, "opens",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_project.Seed.FirstSenseId).Value, "en", "changed gloss"));
        Assert.True(edited.Succeeded, edited.Refusal?.Message);

        var queued = TrialWorkflow.Enqueue(
            new EnqueueTrialRequest(_project.FwDataPath, ProductVersion, created.Value!.ProposalId,
                Words: [SeededProject.FirstForm]),
            _project.ManagedRoot, _parser, BaselineMode.Required, CancellationToken.None);

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.Job.JobId)!.InputJson);
        var prequeue = Assert.Single(input.CliPhases!, phase => phase.Name == TrialPhaseNames.CliPrequeue);
        var detail = prequeue.Detail ?? "no detail";
        Assert.True(detail.StartsWith("store opens 1 in ", StringComparison.Ordinal), detail);
        Assert.True(!detail.Contains(", shared 0", StringComparison.Ordinal) &&
            detail.Contains(", shared ", StringComparison.Ordinal), detail);
    }

    [Fact]
    public void ARunNestedInASharedRunUsesTheSharedStore()
    {
        MotifDatabase? outer = null, inner = null;
        var result = ProjectStoreCommand.RunShared(_project.FwDataPath, ProductVersion, (database, _) =>
        {
            outer = database;
            return ProjectStoreCommand.Run(_project.FwDataPath, ProductVersion, (nested, _) =>
            {
                inner = nested;
                return CommandOutcome<object>.Success(new object());
            });
        });

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Same(outer, inner);
    }

    [Fact]
    public void ARunWithAnotherWorkerVersionOpensItsOwnStoreInsideASharedRun()
    {
        MotifDatabase? outer = null, inner = null;
        var result = ProjectStoreCommand.RunShared(_project.FwDataPath, ProductVersion, (database, _) =>
        {
            outer = database;
            return ProjectStoreCommand.Run(_project.FwDataPath, "1.0", (nested, _) =>
            {
                inner = nested;
                return CommandOutcome<object>.Success(new object());
            });
        });

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.NotNull(inner);
        Assert.NotSame(outer, inner);
    }

    [Fact]
    public void ARunNamingTheSystemClockSharesTheStoreAndAnotherClockOpensItsOwn()
    {
        MotifDatabase? outer = null, system = null, other = null;
        var result = ProjectStoreCommand.RunShared(_project.FwDataPath, ProductVersion, (database, _) =>
        {
            outer = database;
            var named = ProjectStoreCommand.Run(_project.FwDataPath, ProductVersion, (nested, _) =>
            {
                system = nested;
                return CommandOutcome<object>.Success(new object());
            }, timeProvider: TimeProvider.System);
            Assert.True(named.Succeeded, named.Refusal?.Message);
            return ProjectStoreCommand.Run(_project.FwDataPath, ProductVersion, (nested, _) =>
            {
                other = nested;
                return CommandOutcome<object>.Success(new object());
            }, timeProvider: new FixedClock());
        });

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Same(outer, system);
        Assert.NotNull(other);
        Assert.NotSame(outer, other);
    }

    private sealed class FixedClock : TimeProvider
    {
    }

    [Fact]
    public void ARunAfterTheSharedRunHasEndedNeverTouchesItsClosedStore()
    {
        MotifDatabase? outer = null;
        ExecutionContext? leaked = null;
        var ended = ProjectStoreCommand.RunShared(_project.FwDataPath, ProductVersion, (database, _) =>
        {
            outer = database;
            leaked = ExecutionContext.Capture();
            return CommandOutcome<object>.Success(new object());
        });
        Assert.True(ended.Succeeded, ended.Refusal?.Message);

        MotifDatabase? later = null;
        CommandOutcome<object>? outcome = null;
        // A task started inside the run carries its flow, and so the shared entry, past the run's end.
        ExecutionContext.Run(leaked!, _ => outcome = ProjectStoreCommand.Run(_project.FwDataPath, ProductVersion,
            (database, _) =>
            {
                later = database;
                return CommandOutcome<object>.Success(new object());
            }), null);

        Assert.True(outcome!.Succeeded, outcome.Refusal?.Message);
        Assert.NotNull(later);
        Assert.NotSame(outer, later);
    }
}
