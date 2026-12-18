using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Each command that writes a project takes its lease before it opens, so a held lease turns it away before any byte changes.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ProjectWriterLeaseRefusalTests(PristineProjectFixture pristine)
{
    public static TheoryData<string> Writers => ["initialize", "word-forming", "export"];

    [Theory]
    [MemberData(nameof(Writers))]
    public void AWriterRefusesWhileAnotherCallerHoldsTheLeaseAndChangesNothing(string writer)
    {
        var project = pristine.CopyProjectFile();
        var out1 = Path.Combine(Path.GetDirectoryName(project)!, "..", "held-" + Guid.NewGuid().ToString("N") + ".fwbackup");
        var bytes = File.ReadAllBytes(project);
        using var held = ProjectApplyLease.TryAcquire(project)!;

        var refusal = writer switch
        {
            "initialize" => ProjectInitializationCommand.Initialize(
                new ProjectInitializationRequest(project, ProjectInitializationCommand.ConfirmationPhrase),
                Path.Combine(Path.GetDirectoryName(project)!, "..", "worker-" + Guid.NewGuid().ToString("N"))).Refusal,
            "word-forming" => ProjectWordFormingCommand.Add(new ProjectWordFormingRequest(project, "0123456789")).Refusal,
            _ => ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, out1, null), TestActors.Person).Refusal,
        };

        Assert.NotNull(refusal);
        Assert.Equal(RefusalCodes.ApplyInProgress, refusal!.Code);
        Assert.Equal(bytes, File.ReadAllBytes(project));
        Assert.False(File.Exists(out1));
    }

    [Fact]
    public void AnExportOfAnOlderModelIsRefusedAndTheFileIsUntouched()
    {
        var project = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(project);
        var backup = Path.Combine(Path.GetDirectoryName(project)!, "..", "older-" + Guid.NewGuid().ToString("N") + ".fwbackup");

        var refusal = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, backup, null), TestActors.Person).Refusal;

        Assert.Equal(RefusalCodes.ProjectUnloadable, refusal?.Code);
        Assert.Contains("Open this project once in FieldWorks first", refusal!.Message);
        Assert.Equal(before, File.ReadAllBytes(project));
        Assert.False(File.Exists(backup));
    }

    public static TheoryData<string> OlderModelWriters => ["initialize", "word-forming", "apply", "apply-door"];

    [Theory]
    [MemberData(nameof(OlderModelWriters))]
    public void AnOlderModelProjectIsRefusedByEveryLiveWriterAndTheFileIsUntouched(string writer)
    {
        string project;
        using (var scratch = pristine.NewScratch()) project = scratch.ProjectId.Path;
        var proposalId = writer.StartsWith("apply", StringComparison.Ordinal)
            ? ApplyReconciliationTests.CreateMeasuredProposal(project, "older-model",
                CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, SeededProject.FirstGloss + " older")
            : "";
        var before = OlderModelProject.Downgrade(project);

        var refusal = writer switch
        {
            "initialize" => ProjectInitializationCommand.Initialize(
                new ProjectInitializationRequest(project, ProjectInitializationCommand.ConfirmationPhrase),
                Path.Combine(Path.GetDirectoryName(project)!, "..", "worker-" + Guid.NewGuid().ToString("N"))).Refusal,
            "word-forming" => ProjectWordFormingCommand.Add(new ProjectWordFormingRequest(project, "0123456789")).Refusal,
            "apply-door" => PendingChangesWorkflow.Apply(new ApplyRequest(project, "1.0", proposalId, TestActors.Person, Force: true)).Refusal,
            _ => ProposalCommands.Apply(new ApplyRequest(project, "1.0", proposalId, TestActors.Person, Force: true)).Refusal,
        };

        Assert.Equal(RefusalCodes.ProjectUnloadable, refusal?.Code);
        Assert.Contains("Open this project once in FieldWorks first", refusal!.Message);
        Assert.Equal(before, File.ReadAllBytes(project));
    }
}
