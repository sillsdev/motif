using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.LcmUtils;
using System.Security.Cryptography;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Apply keeps one restore point beside the project, and <c>store restore-point</c> puts the project and its Proposal rows back.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ApplyRestorePointTests(PristineProjectFixture pristine) : ApplyPromotionGatingFixtureBase(pristine)
{
    [Fact]
    public void ApplyWritesOneRestorePointAndRestoreBringsBackTheProjectAndTheProposalRows()
    {
        var proposalId = FinalizeAndTrial("restore-point", "restore point gloss");
        var before = SHA256.HashData(File.ReadAllBytes(_fwDataPath));
        var intent = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intent, "Correctness", ("alpha", true));

        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
        Assert.NotEqual(before, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        var point = Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        Assert.Empty(Directory.GetDirectories(ApplyRestorePoint.FolderFor(_fwDataPath), "tmp-*"));
        var report = applied.Value!.RestorePoint;
        Assert.NotNull(report);
        Assert.True(report!.Written);
        Assert.Equal(Path.GetFileName(point), report.Id);
        Assert.Equal(CanonicalId.Parse(proposalId).Value, report.ProposalId);
        Assert.True(report.Schema > 0);
        Assert.Equal(
            new FileInfo(Path.Combine(point, "projectfile")).Length + new FileInfo(Path.Combine(point, "rows.db")).Length,
            report.Bytes);
        Assert.Null(report.Reason);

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
        Assert.Empty(ApplyRestorePoint.ListPoints(_fwDataPath));
    }

    [Fact]
    public void RestoreBringsBackADeletedTextWithItsAnalysesTranslationsNotesAndTags()
    {
        var (textId, parts) = SeedWorkedText();
        var proposalId = FinalizeAndTrial("restore-text", draft =>
        {
            var composed = ProposalCommands.ComposeIntent(new(_fwDataPath, ProductVersion, draft, "compose-delete-text",
                "{\"text\":\"" + CanonicalId.FromGuid(textId).Value + "\",\"expectedTitle\":\"" +
                SeededProject.TextTitle + "\"}"), TestActors.Person);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
        });
        var before = File.ReadAllBytes(_fwDataPath);
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));

        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var without = File.ReadAllText(_fwDataPath);
        Assert.All(parts, id => Assert.DoesNotContain(id.ToString("D"), without, StringComparison.OrdinalIgnoreCase));

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(before, File.ReadAllBytes(_fwDataPath));
        var back = File.ReadAllText(_fwDataPath);
        Assert.All(parts, id => Assert.Contains(id.ToString("D"), back, StringComparison.OrdinalIgnoreCase));
    }

    // The seeded Text and its approved analysis, plus translations, a note and a tag.
    private (Guid Text, Guid[] Parts) SeedWorkedText()
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = loader.LoadCacheForWrite(_fwDataPath, lease);
        var seeded = SeededProject.SeedText(cache, _seed);
        var parts = new List<Guid> { seeded.TextId, seeded.FirstParagraphId, seeded.FirstSegmentId };
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analysis = TsStringUtils.MakeString("a person's words", cache.DefaultAnalWs);
            var segment = services.GetInstance<ISegmentRepository>().GetObject(seeded.FirstSegmentId);
            segment.FreeTranslation.set_String(cache.DefaultAnalWs, analysis);
            var note = services.GetInstance<INoteFactory>().Create();
            segment.NotesOS.Add(note);
            note.Content.set_String(cache.DefaultAnalWs, analysis);
            var paragraph = services.GetInstance<IStTxtParaRepository>().GetObject(seeded.FirstParagraphId);
            var free = services.GetInstance<ICmPossibilityFactory>();
            // A paragraph takes only a back translation.
            cache.LangProject.TranslationTagsOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var type = services.GetInstance<ICmPossibilityRepository>()
                    .TryGetObject(CmPossibilityTags.kguidTranBackTranslation, out var known)
                ? known
                : free.Create(CmPossibilityTags.kguidTranBackTranslation, cache.LangProject.TranslationTagsOA);
            var translation = services.GetInstance<ICmTranslationFactory>().Create(paragraph, type);
            translation.Translation.set_String(cache.DefaultAnalWs, analysis);
            cache.LangProject.TextMarkupTagsOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var group = free.Create(Guid.NewGuid(), cache.LangProject.TextMarkupTagsOA);
            var tag = services.GetInstance<ITextTagFactory>().CreateOnText(
                new AnalysisOccurrence(segment, 0), new AnalysisOccurrence(segment, 0), group);
            parts.AddRange([note.Guid, translation.Guid, tag.Guid]);
        });
        loader.Save(cache);
        return (seeded.TextId, [.. parts]);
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
            ApplyRestorePoint.Promote(ApplyRestorePoint.Stage(database, project, "proposal/" + i), _fwDataPath);
        }

        Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        Assert.Empty(Directory.GetDirectories(ApplyRestorePoint.FolderFor(_fwDataPath), "tmp-*"));
    }

    [Fact]
    public void AKillBetweenWritingTheNewPointAndSwappingItInLeavesTheOldOneValid()
    {
        var proposalId = FinalizeAndTrial("restore-point-kill", "kill gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person)).Succeeded);
        var old = Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var staged = ApplyRestorePoint.Stage(database, project, "proposal/killed");
            Assert.Throws<InvalidOperationException>(() =>
                ApplyRestorePoint.Promote(staged, _fwDataPath, () => throw new InvalidOperationException("killed")));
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

    private string ApplyOne(string draft)
    {
        var proposalId = FinalizeAndTrial(draft, draft + " gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        return proposalId;
    }

    [Fact]
    public void AFailedPointWriteDropsTheOlderPointSoRestoreRefusesAsMissing()
    {
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            ApplyRestorePoint.Promote(ApplyRestorePoint.Stage(database, project, "proposal/older"), _fwDataPath);
        Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        var proposalId = FinalizeAndTrial("restore-point-fault", "fault gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        ApplyRestorePoint.FaultForTest.Value = step => { if (step == "stage") throw new IOException("disk full"); };
        try
        {
            var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            Assert.Contains("earlier one was removed", applied.Value!.ResultNote, StringComparison.Ordinal);
            var report = applied.Value.RestorePoint;
            Assert.NotNull(report);
            Assert.False(report!.Written);
            Assert.Null(report.Id);
            Assert.Null(report.ProposalId);
            Assert.Null(report.Schema);
            Assert.Null(report.Bytes);
            Assert.Contains("disk full", report.Reason, StringComparison.Ordinal);
        }
        finally { ApplyRestorePoint.FaultForTest.Value = null; }

        Assert.Empty(ApplyRestorePoint.ListPoints(_fwDataPath));
        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.StoreRestorePointMissing, restored.Refusal!.Code);
    }

    [Fact]
    public void ARestoreAfterTheProjectChangedSinceTheApplyIsRefusedAndChangesNothing()
    {
        ApplyOne("restore-point-stale");
        File.AppendAllText(_fwDataPath, "\n");
        var edited = SHA256.HashData(File.ReadAllBytes(_fwDataPath));

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.StoreRestorePointStale, restored.Refusal!.Code);
        Assert.Equal(edited, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
    }

    [Fact]
    public void ARestoreAfterOnlyIssueWritesIsRefusedUnderItsOwnCodeAndChangesNothing()
    {
        ApplyOneWithIssues("restore-point-issue");
        AddIssue("First");
        AddIssue("Second");
        var written = SHA256.HashData(File.ReadAllBytes(_fwDataPath));

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.Equal("store.restore-point-issue-changes", restored.Refusal?.Code);
        Assert.Equal(written, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
    }

    [Fact]
    public void AcceptingTheLossRestoresAndKeepsTheReplacedProjectFile()
    {
        ApplyOneWithIssues("restore-point-drop");
        var copy = File.ReadAllBytes(Path.Combine(Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath)), "projectfile"));
        AddIssue("Dropped by the restore");
        var written = File.ReadAllBytes(_fwDataPath);

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath, DropIssueChanges: true));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(copy, File.ReadAllBytes(_fwDataPath));
        Assert.Equal(written, File.ReadAllBytes(restored.Value!.KeptProjectFile!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnyOtherChangeBesideAnIssueWriteLeavesThePointStale(bool editFirst)
    {
        ApplyOneWithIssues("restore-point-mixed");
        if (editFirst) File.AppendAllText(_fwDataPath, "\n");
        AddIssue("First");
        if (!editFirst) File.AppendAllText(_fwDataPath, "\n");

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath, DropIssueChanges: true));

        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.StoreRestorePointStale, restored.Refusal?.Code);
    }

    [Fact]
    public void ADraftEditedAndFinalizedAfterTheApplyKeepsItsWork()
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, "later", null), TestActors.Person).Succeeded);
        var applied = ApplyOne("restore-before-later");
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, "later",
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "later gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(_fwDataPath, "later", "Clarify the first sense gloss", "Written after an Apply.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, "later"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var before = GetRecord(finalized.Value!.ProposalId);

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        var after = GetRecord(finalized.Value.ProposalId);
        Assert.Equal((before.Status, before.IntentDigest), (after.Status, after.IntentDigest));
        Assert.NotEqual("applied", GetRecord(applied).Status);
    }

    [Fact]
    public void ADropRestoreStoppedAfterTheSwapStillNamesTheKeptFileWhenRunAgain()
    {
        ApplyOneWithIssues("restore-point-stopped");
        AddIssue("Dropped by the restore");
        var written = File.ReadAllBytes(_fwDataPath);
        ApplyRestorePoint.FaultForTest.Value = step => { if (step == "swapped") throw new InvalidOperationException("killed"); };
        try
        {
            Assert.ThrowsAny<InvalidOperationException>(() =>
                ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath, DropIssueChanges: true)));
        }
        finally { ApplyRestorePoint.FaultForTest.Value = null; }

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(written, File.ReadAllBytes(restored.Value!.KeptProjectFile!));
        Assert.Empty(Directory.GetFiles(ApplyRestorePoint.FolderFor(_fwDataPath), "*.partial"));
    }

    [Fact]
    public void TheCommandDropsIssueChangesOnlyWhenAskedAndSaysWhatItKept()
    {
        ApplyOneWithIssues("restore-point-command");
        AddIssue("Dropped by the command");
        var root = Path.GetDirectoryName(_fwDataPath)!;

        var refused = CliInProcess.Run(root, null, false, "store", "restore-point", "--project", _fwDataPath);
        var restored = CliInProcess.Run(root, null, false, "store", "restore-point", "--project", _fwDataPath,
            "--drop-issue-changes");

        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("--drop-issue-changes", refused.Error, StringComparison.Ordinal);
        Assert.Equal(0, restored.ExitCode);
        var kept = Assert.Single(Directory.GetFiles(ApplyRestorePoint.FolderFor(_fwDataPath), "replaced-*.fwdata"));
        Assert.Contains("is kept at " + kept, restored.Output, StringComparison.Ordinal);
        Assert.Contains("The restore point is used up and has been removed.", restored.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARestoreGivesAnAnchorBackOnlyToTheRevisionItWasMadeFor(bool finalizedAgain)
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        var id = FinalizeGloss("later", () => Assert.True(ProposalCommands.New(
            new NewDraftRequest(_fwDataPath, ProductVersion, "later", null), TestActors.Person).Succeeded));
        var anchor = "{\"IntentDigest\":\"" + GetRecord(id).IntentDigest + "\"}";
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            new ProposalRepository(database).SetAnchor(CanonicalId.Parse(id), anchor);
        ApplyOne("restore-anchor");
        Assert.Null(GetRecord(id).AnchorJson);
        if (finalizedAgain)
            FinalizeGloss("later-again", () => Assert.True(ProposalCommands.Reopen(
                new ReopenRequest(_fwDataPath, ProductVersion, "later-again", id), TestActors.Person).Succeeded));

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(finalizedAgain ? null : anchor, GetRecord(id).AnchorJson);
    }

    private string FinalizeGloss(string draft, Action open)
    {
        open();
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, draft,
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, draft + " gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(_fwDataPath, draft, "Clarify the first sense gloss", "Exercise an anchor.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return finalized.Value!.ProposalId;
    }

    [Fact]
    public void ARestorePointOfAnotherShapeIsRefusedAsInvalidAndNamesItsProjectCopy()
    {
        ApplyOne("restore-old-shape");
        var point = Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        var manifestPath = Path.Combine(point, "restore-point.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
        manifest["Version"] = 1;
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var applied = File.ReadAllBytes(_fwDataPath);

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.StoreRestorePointInvalid, restored.Refusal?.Code);
        Assert.Contains(Path.Combine(point, "projectfile"), restored.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(applied, File.ReadAllBytes(_fwDataPath));
    }

    // Finalize files an issue and saves the project.
    private void ApplyOneWithIssues(string draft)
    {
        AddIssueFields();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, draft, null), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, draft,
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, draft + " gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(_fwDataPath, draft, "Clarify the first sense gloss", "Exercise a restore.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        var dryRun = DryRunJobRunner.Run(_fwDataPath, ProductVersion, proposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private void AddIssueFields()
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = loader.LoadCacheForWrite(_fwDataPath, lease);
        MotifIssueSchema.Create(cache);
        loader.Save(cache);
    }

    private void AddIssue(string title)
    {
        var added = IssueCommands.Add(new AddIssueRequest(_fwDataPath, ProductVersion, title), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
    }

    [Fact]
    public void ARestoreWhileFieldWorksHoldsTheProjectIsRefused()
    {
        ApplyOne("restore-point-lock");
        var applied = SHA256.HashData(File.ReadAllBytes(_fwDataPath));
        File.WriteAllText(_fwDataPath + ".lock", "");
        try
        {
            var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

            Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.ProjectInUse, restored.Refusal!.Code);
            Assert.Equal(applied, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        }
        finally { File.Delete(_fwDataPath + ".lock"); }
    }

    [Fact]
    public void ARestoreWhileAnApplyHoldsTheProjectLeaseIsRefusedAsBusy()
    {
        ApplyOne("restore-point-busy");
        using var lease = ProjectApplyLease.TryAcquire(_fwDataPath);
        Assert.NotNull(lease);

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.Equal("apply.in-progress", restored.Refusal!.Code);
    }

    [Fact]
    public void ARowsFailureAfterTheFileSwapPutsTheFileBackAndNamesTheCode()
    {
        var proposalId = ApplyOne("restore-point-rows");
        var applied = SHA256.HashData(File.ReadAllBytes(_fwDataPath));
        ApplyRestorePoint.FaultForTest.Value = step => { if (step == "rows") throw new InvalidOperationException("rows failed"); };
        try
        {
            var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

            Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.StoreRestorePointRowsFailed, restored.Refusal!.Code);
        }
        finally { ApplyRestorePoint.FaultForTest.Value = null; }

        Assert.Equal(applied, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        Assert.Equal("applied", GetRecord(proposalId).Status);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_fwDataPath)!, "*.restore-*"));
    }

    [Fact]
    public void AFailedPromoteThroughApplyDropsTheOlderPointAndSaysSo()
    {
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            ApplyRestorePoint.Promote(ApplyRestorePoint.Stage(database, project, "proposal/older"), _fwDataPath);
        var proposalId = FinalizeAndTrial("restore-point-promote", "promote gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        ApplyRestorePoint.FaultForTest.Value = step => { if (step == "promote") throw new IOException("rename failed"); };
        try
        {
            var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            Assert.Contains("earlier restore point was removed", applied.Value!.ResultNote, StringComparison.Ordinal);
            var report = applied.Value.RestorePoint;
            Assert.NotNull(report);
            Assert.False(report!.Written);
            Assert.Null(report.Id);
            Assert.Null(report.ProposalId);
            Assert.Null(report.Schema);
            Assert.Null(report.Bytes);
            Assert.Contains("rename failed", report.Reason, StringComparison.Ordinal);
        }
        finally { ApplyRestorePoint.FaultForTest.Value = null; }

        Assert.Empty(ApplyRestorePoint.ListPoints(_fwDataPath));
    }

    [Fact]
    public void ASaveFailureThroughApplyKeepsOneCleanCopyAndNamesItInTheRefusal()
    {
        var proposalId = FinalizeAndTrial("restore-point-save", "save gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var before = SHA256.HashData(File.ReadAllBytes(_fwDataPath));
        ApplyRestorePoint.FaultForTest.Value = step => { if (step == "save") throw new IOException("save failed"); };
        try
        {
            var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

            Assert.False(applied.Succeeded);
            Assert.Contains("is saved in", applied.Refusal!.Message, StringComparison.Ordinal);
        }
        finally { ApplyRestorePoint.FaultForTest.Value = null; }

        var kept = Assert.Single(Directory.GetDirectories(ApplyRestorePoint.FolderFor(_fwDataPath), "save-failed-*"));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(Directory.GetFiles(kept, "projectfile")[0])));
        Assert.Empty(Directory.GetDirectories(ApplyRestorePoint.FolderFor(_fwDataPath), "tmp-*"));
    }

    [Fact]
    public void ARestoreKilledBetweenTheSwapAndTheRowsCommitIsFinishedByRunningItAgain()
    {
        var proposalId = ApplyOne("restore-point-resume");
        var point = Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        var restoredFile = File.ReadAllBytes(Path.Combine(point, "projectfile"));
        // A kill after the swap leaves the pre-Apply file in place and the post-Apply file in .restore-old-*.
        File.Copy(_fwDataPath, _fwDataPath + ".restore-old-killed");
        File.WriteAllBytes(_fwDataPath, restoredFile);
        Assert.Equal("applied", GetRecord(proposalId).Status);

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.NotEqual("applied", GetRecord(proposalId).Status);
        Assert.Equal(SHA256.HashData(restoredFile), SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_fwDataPath)!, "*.restore-*"));
    }

    [Fact]
    public void ARestorePointIsOneShotSoASecondRestoreRefusesAndKeepsLaterRows()
    {
        ApplyOne("restore-point-once");
        Assert.True(ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath)).Succeeded);
        Assert.Empty(ApplyRestorePoint.ListPoints(_fwDataPath));
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, "restore-point-later", null), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, "restore-point-later",
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "later gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(_fwDataPath, "restore-point-later", "Later gloss", "Written after the restore.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, "restore-point-later"));
        Assert.True(finalized.Succeeded);
        var later = finalized.Value!.ProposalId;

        var again = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.False(again.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.StoreRestorePointMissing, again.Refusal!.Code);
        Assert.NotNull(GetRecord(later));
    }

    [Fact]
    public void ApplyJsonIncludesRestorePointOnSuccessAndWhenAlreadyApplied()
    {
        var proposalId = FinalizeAndTrial("restore-point-json", "restore point json gloss");
        var intent = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intent, "Correctness", ("alpha", true));
        var workerRoot = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "worker");
        Directory.CreateDirectory(workerRoot);

        var first = CliInProcess.Run(workerRoot, null, false, "apply", "--proposal", proposalId, "--project", _fwDataPath,
            "--no-trial", "--no-background", "--json");
        Assert.True(first.ExitCode == 0, first.Error + first.Output);
        var point = Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));
        using (var doc = System.Text.Json.JsonDocument.Parse(first.Output))
        {
            var report = doc.RootElement.GetProperty("receipt").GetProperty("restorePoint");
            Assert.True(report.GetProperty("written").GetBoolean());
            Assert.Equal(Path.GetFileName(point), report.GetProperty("id").GetString());
            Assert.Equal(CanonicalId.Parse(proposalId).Value, report.GetProperty("proposalId").GetString());
            Assert.True(report.GetProperty("schema").GetInt32() > 0);
            Assert.Equal(
                new FileInfo(Path.Combine(point, "projectfile")).Length + new FileInfo(Path.Combine(point, "rows.db")).Length,
                report.GetProperty("bytes").GetInt64());
            Assert.False(report.TryGetProperty("reason", out _));
        }

        var second = CliInProcess.Run(workerRoot, null, false, "apply", "--proposal", proposalId, "--project", _fwDataPath,
            "--no-trial", "--no-background", "--json");
        Assert.True(second.ExitCode == 0, second.Error + second.Output);
        using (var doc = System.Text.Json.JsonDocument.Parse(second.Output))
        {
            var receipt = doc.RootElement.GetProperty("receipt");
            Assert.True(receipt.GetProperty("alreadyApplied").GetBoolean());
            var report = receipt.GetProperty("restorePoint");
            Assert.False(report.GetProperty("written").GetBoolean());
            Assert.False(report.TryGetProperty("id", out _));
            Assert.False(report.TryGetProperty("proposalId", out _));
            Assert.False(report.TryGetProperty("schema", out _));
            Assert.False(report.TryGetProperty("bytes", out _));
            Assert.Contains("already applied", report.GetProperty("reason").GetString(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
