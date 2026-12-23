using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialParserStampTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task ATrialRecordsTheParserItsRunnerWasGivenAndNotTheOneItsEnvironmentNames()
    {
        using var projectFiles = new WalkthroughProject(pristine);
        var given = FakeParser.CopyReportingVersion(Path.Combine(projectFiles.ManagedRoot, "given"), "9.9.9");
        FakeParser.ReadVersion(given);
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(projectFiles.FwDataPath), projectFiles.ManagedRoot).Succeeded);
        var created = ProposalCommands.New(new(projectFiles.FwDataPath, MotifProductVersion.CurrentText,
            "parser-stamp", "A Trial for its parser stamp."), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, "parser-stamp",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(projectFiles.Seed.FirstSenseId).Value,
            "en", "measured gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, created.Value!.ProposalId, Words: [SeededProject.FirstForm]),
            projectFiles.ManagedRoot, given, BaselineMode.Required, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);

        // The runner's environment still names the parser it was first started under.
        using var environment = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });
        var project = new ProjectLocator(Path.GetFullPath(projectFiles.FwDataPath),
            Path.GetFileNameWithoutExtension(projectFiles.FwDataPath));
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        using var database = ProjectMotifDatabase.Open(projectFiles.FwDataPath);
        var baselines = new BaselineRepository(database);
        using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)!.Token);
        using var invoker = new PanGlossInvoker(given);
        var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project,
            new RunnerOptions { Root = Path.Combine(projectFiles.ManagedRoot, "runner"), ParserPath = given },
            invoker, "parser-stamp-runner", lanes);

        await loop.RunUntilIdleAsync(CancellationToken.None);

        var job = new JobRepository(database).Get(queued.Value!.Job.JobId)!;
        Assert.Equal(JobStatus.Completed, job.Status);
        var made = TrialBuildIdentity.MadeBy(job.ResultJson)!;
        Assert.Contains("9.9.9", made.PanglossVersion, StringComparison.Ordinal);
        Refusal? Apply(string? parser) => TrialBuildCheck.Refuse(
            made, project.FullFwDataPath, created.Value.ProposalId, job.JobId, parser);
        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, Apply(null)?.Code);
        Assert.Null(Apply(given));
    }
}
