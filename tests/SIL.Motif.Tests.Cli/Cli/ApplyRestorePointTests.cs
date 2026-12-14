using System.Security.Cryptography;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Apply keeps one restore point beside the project, and <c>store restore-point</c> puts the project and its Proposal rows back.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ApplyRestorePointTests(PristineProjectFixture pristine) : ApplyPromotionGatingFixtureBase(pristine)
{
    [Fact]
    public void ApplyWritesOneRestorePointAndRestoreBringsBackTheProjectAndTheProposalRows()
    {
        var proposalId = FinalizeAndTrial("restore-point", "restore point gloss");
        var before = SHA256.HashData(File.ReadAllBytes(_fwDataPath));
        var intent = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intent, "Correctness", ("alpha", true));

        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
        Assert.NotEqual(before, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        Assert.Empty(Directory.GetDirectories(ApplyRestorePoint.FolderFor(_fwDataPath), "tmp-*"));

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        var record = GetRecord(proposalId);
        Assert.NotEqual("applied", record.Status);
        Assert.Equal(intent, record.IntentDigest);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $id;";
        count.Parameters.AddWithValue("$id", CanonicalId.Parse(proposalId).Value);
        Assert.Equal(0L, count.ExecuteScalar());
        Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
    }

    [Fact]
    public void RestoreWithNoRestorePointRefusesWithItsCode()
    {
        var result = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.False(result.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.StoreRestorePointMissing, result.Refusal!.Code);
    }

    [Fact]
    public void FiveStagedAndPromotedPointsLeaveExactlyOne()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        for (var i = 0; i < 5; i++)
        {
            ApplyRestorePoint.Promote(ApplyRestorePoint.Stage(database, project, "proposal/" + i));
        }

        Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        Assert.Empty(Directory.GetDirectories(ApplyRestorePoint.FolderFor(_fwDataPath), "tmp-*"));
    }

    [Fact]
    public void AKillBetweenWritingTheNewPointAndSwappingItInLeavesTheOldOneValid()
    {
        var proposalId = FinalizeAndTrial("restore-point-kill", "kill gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId)).Succeeded);
        var old = Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var staged = ApplyRestorePoint.Stage(database, project, "proposal/killed");
            Assert.Throws<InvalidOperationException>(() =>
                ApplyRestorePoint.Promote(staged, () => throw new InvalidOperationException("killed")));
            Assert.Equal([old], ApplyRestorePoint.ListPoints(_fwDataPath));
        }
        Assert.True(ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath)).Succeeded);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            // The next stage clears the half-written folder the kill left.
            ApplyRestorePoint.Stage(database, project, "proposal/next").Discard();
        }
        Assert.Empty(Directory.GetDirectories(ApplyRestorePoint.FolderFor(_fwDataPath), "tmp-*"));
    }
}
