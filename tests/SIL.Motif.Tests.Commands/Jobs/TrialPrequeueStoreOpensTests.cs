using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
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
        Assert.StartsWith("store opens 1 in ", prequeue.Detail);
    }
}
