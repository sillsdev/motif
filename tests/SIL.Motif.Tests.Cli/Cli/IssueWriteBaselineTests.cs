using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>An issue write saves the project without making its Baseline or what a Trial measured stale.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class IssueWriteBaselineTests(PristineProjectFixture pristine) : ApplyPromotionGatingFixtureBase(pristine)
{
    [Fact]
    public void AFinalizeThatFilesAnIssueLeavesTheBaselineCurrent()
    {
        Prepare();
        var id = Finalize("files-an-issue");

        Assert.NotEmpty(IssueCommands.List(new ListIssuesRequest(_fwDataPath, ProductVersion)).Value!.Items);
        AssertDryRunAndTrialAccepted(id);
    }

    [Fact]
    public void AddingIssuesLeavesTheBaselineAndTheStoredReadsCurrent()
    {
        Prepare();
        var id = Finalize("before-adding");
        Capture();
        var ticks = File.GetLastWriteTimeUtc(_fwDataPath).Ticks;
        StoreQuerySnapshot(ticks);

        AddIssue("First");
        AddIssue("Second");

        Assert.Equal(EvidenceFreshness.Current, CurrentEvidenceQuery.ReadCurrentEvidence(_fwDataPath).Value!.Freshness);
        Assert.Equal(File.GetLastWriteTimeUtc(_fwDataPath).Ticks, QuerySnapshotTicks());
        Assert.True(ProgressQuery.Query(new ProgressRequest(_fwDataPath, new ProgressScope("texts")))
            .Value!.Freshness.JudgementsCurrent);
        AssertDryRunAndTrialAccepted(id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnyOtherSaveStillMakesTheBaselineStale(bool savedBeforeTheIssueWrite)
    {
        Prepare();
        var id = Finalize("other-save");
        Capture();

        if (savedBeforeTheIssueWrite) CreateWordform("elsewhere");
        AddIssue("First");
        if (!savedBeforeTheIssueWrite) CreateWordform("elsewhere");

        Assert.Equal("change.refresh-required", DryRunRefusal(id));
    }

    // A process that dies before moving the stamp leaves the Baseline stale, never wrong; a capture repairs it.
    [Fact]
    public void AWriteStoppedBeforeTheStampMovesIsRepairedByACapture()
    {
        Prepare();
        var id = Finalize("stopped");
        Capture();

        using (IssueCommands.BeforeBaselineMove.Set(() => throw new IOException("stopped"))) AddIssue("First");

        Assert.Equal("change.refresh-required", DryRunRefusal(id));
        Capture();
        Assert.Null(DryRunRefusal(id));
    }

    [Fact]
    public void AnotherProgramsWriteAfterTheSaveIsNotTakenAsCurrent()
    {
        Prepare();
        var id = Finalize("unlocked-writer");
        Capture();

        using (IssueCommands.BeforeBaselineMove.Set(() => File.AppendAllText(_fwDataPath, "\n"))) AddIssue("First");

        Assert.Equal("change.refresh-required", DryRunRefusal(id));
    }

    private void Prepare()
    {
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, lease))
        {
            MotifIssueSchema.Create(cache);
            loader.Save(cache);
        }
        Capture();
    }

    private void Capture() =>
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);

    // Finalize files an issue for the Proposal, which saves the project.
    private string Finalize(string draft)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, draft, null), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, draft,
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, draft), TestActors.Person).Succeeded);
        DraftRationale.Author(_fwDataPath, draft, "Clarify the first sense gloss", "Exercise an issue write.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return finalized.Value!.ProposalId;
    }

    private void AddIssue(string title)
    {
        var added = IssueCommands.Add(new AddIssueRequest(_fwDataPath, ProductVersion, title), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
    }

    private string? DryRunRefusal(string proposalId) =>
        JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, proposalId, NoBackground: true)).Refusal?.Code;

    private void AssertDryRunAndTrialAccepted(string proposalId)
    {
        Assert.Null(DryRunRefusal(proposalId));
        var trial = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, proposalId,
            Words: ["alpha"], NoBackground: true));
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
    }

    // What a Trial leaves for the forms query, stamped with the save it measured.
    private void StoreQuerySnapshot(long ticks)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO query_snapshot VALUES (1, 'job/t', 'g', 'b', 'qaa', '[]', 0, $ticks, " +
            "'2026-01-01T00:00:00Z', 0, '{}');";
        command.Parameters.AddWithValue("$ticks", ticks);
        command.ExecuteNonQuery();
    }

    private long QuerySnapshotTicks()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SourceWriteTicks FROM query_snapshot WHERE Id = 1;";
        return (long)command.ExecuteScalar()!;
    }
}
