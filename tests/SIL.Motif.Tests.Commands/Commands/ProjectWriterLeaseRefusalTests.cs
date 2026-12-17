using SIL.Motif.Commands;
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
            _ => ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, out1, null)).Refusal,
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

        var refusal = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, backup, null)).Refusal;

        Assert.Equal(RefusalCodes.ProjectUnloadable, refusal?.Code);
        Assert.Contains("Open it once in FieldWorks", refusal!.Message);
        Assert.Equal(before, File.ReadAllBytes(project));
        Assert.False(File.Exists(backup));
    }
}
