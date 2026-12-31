using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using static SIL.Motif.Tests.Commands.OlderStoreFixture;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A store whose upgrade or restore was killed partway never reads as a project without one, and no declaration is lost.
/// </summary>
public sealed class StoppedUpgradeTests : IDisposable
{
    // These tests are about what an upgrade does, so each asks for one the way `open` does.
    private readonly IDisposable _upgrade = StoreUpgradeRequest.Allow(deleteSavedResults: true);
    private readonly string _root = MachineScope.Scratch("motif-stopped-upgrade", Guid.NewGuid().ToString("N"));
    private string FwData => Path.Combine(_root, "project.fwdata");
    private string Store => Path.Combine(_root, "project.motif.db");
    private string Pending => Store + ".rebuilding";
    private string Backups => Path.Combine(_root, "project.motif-backups");
    private ProjectLocator Project => new(FwData, "project");

    public StoppedUpgradeTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(FwData, "<languageproject />");
        Seed(Store, Project);
        StoreFiles.Quiesce(Store);
    }

    public void Dispose()
    {
        _upgrade.Dispose();
        StoreFiles.Quiesce(Store);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData("backed-up")]
    [InlineData("building")]
    [InlineData("carried")]
    [InlineData("old-moved")]
    [InlineData("main-removed")]
    [InlineData("old-removed")]
    [InlineData("rebuilt")]
    [InlineData("opened")]
    public async Task AKillAtAnyStepNeverReadsAsNoStoreAndTheNextWriteHasEveryDeclaration(string step)
    {
        var expected = UpgradedCounts();

        await KillOpenAt(step);

        AssertNeverAbsent(expected);
        Open();
        AssertEverything(expected);
    }

    [Theory]
    [InlineData("old-moved")]
    [InlineData("old-removed")]
    public async Task AWriteWithNoReadFirstFinishesTheUpgrade(string step)
    {
        var expected = UpgradedCounts();
        await KillOpenAt(step);

        Open();

        AssertEverything(expected);
    }

    [Fact]
    public async Task AKillWhileRecoveringIsRecoveredToo()
    {
        var expected = UpgradedCounts();
        await KillOpenAt("main-removed");

        await KillOpenAt("recovered");

        AssertNeverAbsent(expected);
        Open();
        AssertEverything(expected);
    }

    [Fact]
    public async Task TwoOpensAtOnceDuringRecoveryBothSeeEveryDeclaration()
    {
        var expected = UpgradedCounts();
        await KillOpenAt("old-moved");

        await Task.WhenAll(Task.Run(Open), Task.Run(Open));

        AssertEverything(expected);
    }

    [Fact]
    public async Task AReadWhileAnotherProcessRecoversSaysBusyNotBroken()
    {
        await KillOpenAt("old-removed");
        using var owner = MotifSqliteStore.AcquireOwnershipForTesting(Store, TimeSpan.FromSeconds(5));

        var read = Backlog();

        Assert.Equal("project.busy", read.Refusal?.Code);
    }

    [Theory]
    [InlineData("cut short")]
    [InlineData("empty")]
    public async Task AnIncompleteNewStoreIsNeverTakenAndTheOldStoreStays(string damage)
    {
        await KillOpenAt("old-removed");
        var bytes = damage == "empty" ? [] : File.ReadAllBytes(Pending)[..8192];
        File.WriteAllBytes(Pending, bytes);
        var old = Assert.Single(Directory.GetDirectories(Backups));

        var read = Backlog();
        var opened = ProposalCommandsOpen();

        Assert.Equal(RefusalCodes.StoreOtherVersion, read.Refusal?.Code);
        Assert.False(read.Refusal!.Facts.ContainsKey(RefusalFactNames.StoreUpgradable));
        Assert.Contains("motif store restore", read.Refusal.Message, StringComparison.Ordinal);
        Assert.False(opened.Succeeded);
        Assert.False(File.Exists(Store));
        Assert.Equal(bytes, File.ReadAllBytes(Pending));
        Assert.True(File.Exists(Path.Combine(old, "store.sqlite")));
        Assert.True(File.Exists(Path.Combine(old, "motif-backup.json")), "the restore the refusal names needs the receipt");

        var restored = StoreBackupCommand.Restore(new StoreRestoreRequest(FwData, old));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        File.Delete(Pending);
        Open();
        AssertEverything(UpgradedCounts());
    }

    [Theory]
    [InlineData("old-moved")]
    [InlineData("old-removed")]
    public async Task BackupAndCopyNeverSayThereIsNoStore(string step)
    {
        await KillOpenAt(step);

        var copy = ProjectCopyCommand.Copy(new ProjectCopyRequest(FwData, Path.Combine(_root, "copy", "copy.fwdata"), WithStore: true),
            Actor.Person("test"), Path.Combine(_root, "wr"));
        Assert.Equal(RefusalCodes.StoreOtherVersion, copy.Refusal?.Code);
        var backup = StoreBackupCommand.Backup(new StoreBackupRequest(FwData), Actor.Person("test"));

        Assert.True(backup.Succeeded, backup.Refusal?.Message);
        Assert.True(File.Exists(Store));
    }

    [Fact]
    public async Task APruneNeverDeletesAMovedStoreThatHasNoReceipt()
    {
        await KillOpenAt("old-moved");
        var moved = Assert.Single(Directory.GetDirectories(Backups));
        foreach (var n in new[] { 1, 2, 3 })
        {
            var later = Path.Combine(Backups, $"pre-upgrade-schema91-2999010{n}T000000000Z");
            Directory.CreateDirectory(later);
            File.WriteAllText(Path.Combine(later, "motif-backup.json"), "{\"schemaVersion\":91}");
        }

        StoreBackupRetention.Prune(Backups, StoreBackups.PreUpgrade, null, MotifSchema.CurrentSchema,
            new StoreBackupRetentionPolicy(1, long.MaxValue), Store);

        Assert.True(File.Exists(Path.Combine(moved, "store.sqlite")));
    }

    [Fact]
    public void AKilledRestoreNeverReadsAsNoStore()
    {
        Open();
        var made = StoreBackupCommand.Backup(new StoreBackupRequest(FwData), Actor.Person("test"));
        Assert.True(made.Succeeded, made.Refusal?.Message);
        var expected = Counts(Store);
        StoreFiles.Quiesce(Store);
        using (StoreBackupCommand.StepHook.Set(reached =>
                   { if (reached == "old-store-moved") throw new InvalidOperationException("killed"); }))
            Assert.Throws<InvalidOperationException>(() =>
                StoreBackupCommand.Restore(new StoreRestoreRequest(FwData, made.Value!.BackupDirectory)));
        Assert.False(File.Exists(Store));

        var read = Backlog();

        Assert.Equal(RefusalCodes.StoreOtherVersion, read.Refusal?.Code);
        Assert.Contains("motif store restore '" + made.Value!.BackupDirectory, read.Refusal!.Message, StringComparison.Ordinal);
        Assert.False(ProposalCommandsOpen().Succeeded);
        Assert.False(File.Exists(Store));
        var again = StoreBackupCommand.Restore(new StoreRestoreRequest(FwData, made.Value.BackupDirectory));
        Assert.True(again.Succeeded, again.Refusal?.Message);
        AssertEverything(expected);
    }

    [Fact]
    public void TheStoreAnEarlierBuildLeftMidSwapNeverReadsAsNoStore()
    {
        File.Move(Store, Store + ".schema91.bak");
        File.WriteAllText(Store + ".upgrading", "built by an earlier build");

        Assert.Equal(RefusalCodes.StoreOtherVersion, Backlog().Refusal?.Code);
        Assert.False(ProposalCommandsOpen().Succeeded);
        Assert.False(File.Exists(Store));
    }

    [Fact]
    public void AFullDiskDuringTheReceiptPutsTheOldStoreBack()
    {
        using (MotifSqliteStore.StepHook.Set(reached => { if (reached == "old-moved") throw new IOException("disk full"); }))
            Assert.False(ProposalCommandsOpen().Succeeded);

        Assert.True(File.Exists(Store));
        Assert.False(File.Exists(Pending));
        var expected = UpgradedCounts();
        Open();
        AssertEverything(expected);
    }

    [Fact]
    public async Task ARestoreAfterAStoppedUpgradeRemovesTheNewStoreSoNoLaterOpenInstallsIt()
    {
        var backup = BackupThenOlderStore();
        await KillOpenAt("carried");
        Assert.True(File.Exists(Pending));
        using (StoreBackupCommand.StepHook.Set(reached =>
                   { if (reached == "old-store-moved") throw new InvalidOperationException("killed"); }))
            Assert.Throws<InvalidOperationException>(() =>
                StoreBackupCommand.Restore(new StoreRestoreRequest(FwData, backup)));

        var opened = ProposalCommandsOpen();

        Assert.False(File.Exists(Pending));
        Assert.False(opened.Succeeded);
        Assert.Contains("motif store restore '" + backup, opened.Refusal!.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Store));
    }

    [Fact]
    public async Task AKillBetweenRemovingTheNewStoreAndMovingTheOldOneLeavesTheOldStore()
    {
        var backup = BackupThenOlderStore();
        var expected = UpgradedCounts();
        await KillOpenAt("carried");
        using (StoreBackupCommand.StepHook.Set(reached =>
                   { if (reached == "rebuilding-removed") throw new InvalidOperationException("killed"); }))
            Assert.Throws<InvalidOperationException>(() =>
                StoreBackupCommand.Restore(new StoreRestoreRequest(FwData, backup)));
        Assert.False(File.Exists(Pending));
        Assert.True(File.Exists(Store));

        Open();

        AssertEverything(expected);
    }

    [Theory]
    [InlineData("cut short")]
    [InlineData("missing receipt, newer build")]
    public async Task TheRestoreCommandTheRefusalPrintsWorksWhenTheNewStoreIsUnusable(string damage)
    {
        var expected = UpgradedCounts();
        await KillOpenAt("old-moved");
        if (damage == "cut short") File.WriteAllBytes(Pending, File.ReadAllBytes(Pending)[..8192]);
        else
        {
            using var db = OlderStoreFixture.Open(Pending);
            Execute(db, $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};");
        }

        var refused = ProposalCommandsOpen();
        var printed = System.Text.RegularExpressions.Regex.Match(refused.Refusal!.Message, "motif store restore '([^']+)'");
        Assert.True(printed.Success, refused.Refusal.Message);
        var start = CliProcess.Start(IsolatedRunner.Options(Path.Combine(_root, "wr")), "store", "restore",
            printed.Groups[1].Value, "--project", FwData);
        using var child = TestChildren.Start(start);
        await Wait.Bound(child.Exited, "the printed restore to exit");

        Assert.True(child.ExitCode == 0, await child.Output + await child.Error);
        Assert.False(File.Exists(Pending));
        Open();
        AssertEverything(expected);
    }

    [Fact]
    public void ARestoreKilledByABuildThatRecordedNoBackupNamesTheMovedStore()
    {
        var moved = Path.Combine(Backups, "pre-restore-20260101T000000000Z", "moved");
        Directory.CreateDirectory(moved);
        File.WriteAllText(Path.Combine(moved, "..", "restore-incomplete"), "");
        File.Move(Store, Path.Combine(moved, "store.sqlite"));
        File.WriteAllText(Path.Combine(moved, "store.sqlite.again-2"), "later");

        var message = Backlog().Refusal!.Message;

        Assert.DoesNotContain("restore ''", message, StringComparison.Ordinal);
        Assert.Contains("store.sqlite.again-2' to '" + Store, message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEarlierBuildsSwapNamesTheNewestCopyOfTheHighestSchemaAndItsSidecars()
    {
        File.Move(Store, Store + ".schema91.bak");
        File.Copy(Store + ".schema91.bak", Store + ".schema9.bak");
        File.Copy(Store + ".schema91.bak", Store + ".schema91.bak2");
        File.WriteAllText(Store + ".schema91.bak2-wal", "rows");
        File.WriteAllText(Store + ".upgrading", "built by an earlier build");

        var message = Backlog().Refusal!.Message;

        Assert.Contains($"rename '{Store}.schema91.bak2' to '{Store}', '{Store}.schema91.bak2-wal' to '{Store}-wal'.",
            message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailureAfterTheOldStoreMovedSaysTheNextOpenFinishes()
    {
        MotifStoreUpgradeFailedException failed;
        using (MotifSqliteStore.StepHook.Set(reached => { if (reached == "old-removed") throw new IOException("in use"); }))
            failed = Assert.Throws<MotifStoreUpgradeFailedException>(Open);

        Assert.Equal(MotifStoreUpgradeFailedException.SwapStep, failed.Step);
    }

    [Fact]
    public async Task OpeningAfterARecoveredStoppedUpgradeReportsTheOldSchemaAndCounts()
    {
        await KillOpenAt("old-removed");
        var backup = Assert.Single(Directory.GetDirectories(Backups));
        var oldSchema = MotifDatabase.ReadStoreFileFacts(Path.Combine(backup, StoreBackups.StoreName)).SchemaVersion;

        using var notices = StoreUpgradeNotices.Begin();
        var opened = ProposalCommandsOpen();

        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        Assert.Equal(StoreOpenState.Upgraded, opened.Value!.State);
        Assert.Equal(oldSchema, opened.Value.FromSchema);
        Assert.Equal(MotifSchema.CurrentSchema, opened.Value.ToSchema);
        var notice = Assert.Single(notices.Notices);
        Assert.Equal(oldSchema, notice.FromSchema);
        Assert.Equal(backup, notice.BackupDirectory);
        Assert.True(notice.Kept.GetValueOrDefault("Proposals") > 0, notice.Message);
        Assert.Contains("kept ", notice.Message, StringComparison.Ordinal);
        Assert.Contains(backup, notice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AZeroLengthReceiptIsRepairedEvenWhenTheRebuildingFileIsGone()
    {
        await KillOpenAt("old-moved");
        var backup = Assert.Single(Directory.GetDirectories(Backups));
        var receiptPath = Path.Combine(backup, StoreBackups.ReceiptName);
        File.WriteAllBytes(receiptPath, []);
        File.Delete(Pending);

        var refused = ProposalCommandsOpen();

        Assert.Equal(RefusalCodes.StoreOtherVersion, refused.Refusal?.Code);
        Assert.True(new FileInfo(receiptPath).Length > 0, "zero-length receipt was not repaired");
        var restored = StoreBackupCommand.Restore(new StoreRestoreRequest(FwData, backup));
        Assert.True(restored.Succeeded, restored.Refusal?.Message);
    }

    [Fact]
    public async Task ARecoveredUpgradeNeverReportsAnOlderBackupWhenTheNewestReceiptFails()
    {
        await KillOpenAt("old-moved");
        var newest = Assert.Single(Directory.GetDirectories(Backups));
        var older = Path.Combine(Backups, "pre-upgrade-schema90-20200101T000000000Z");
        Directory.CreateDirectory(older);
        File.Copy(Path.Combine(newest, StoreBackups.StoreName), Path.Combine(older, StoreBackups.StoreName));
        File.WriteAllText(Path.Combine(older, StoreBackups.ReceiptName), "{\"schemaVersion\":90}");
        File.WriteAllBytes(Path.Combine(newest, StoreBackups.StoreName), System.Text.Encoding.UTF8.GetBytes("not sqlite"));

        using var notices = StoreUpgradeNotices.Begin();
        var opened = ProposalCommandsOpen();

        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        Assert.Empty(notices.Notices);
    }

    [Fact]
    public async Task TwoLiveProcessesOpeningAnOlderStoreFinishTheUpgradeWithAllDataIntact()
    {
        var expected = UpgradedCounts();
        var options = IsolatedRunner.Options(Path.Combine(_root, "wr"));
        var firstStart = CliProcess.Start(options, "open", FwData, "--delete-saved-results", "--json");
        var secondStart = CliProcess.Start(options, "open", FwData, "--delete-saved-results", "--json");
        CliProcess.UnderFaultHost(firstStart, "--no-runner");
        CliProcess.UnderFaultHost(secondStart, "--no-runner");
        using var first = TestChildren.Start(firstStart);
        using var second = TestChildren.Start(secondStart);
        await Wait.Bound(Task.WhenAll(first.Exited, second.Exited), "both live opens to exit",
            timeout: TimeSpan.FromSeconds(120));

        var firstErr = await first.Error;
        var secondErr = await second.Error;
        // The fixture .fwdata is a stub, so each open stops at project.refused after the store upgrade finishes.
        var sawUpgraded = false;
        foreach (var (name, code, error) in new[] { ("first", first.ExitCode, firstErr), ("second", second.ExitCode, secondErr) })
        {
            if (code == 0) continue;
            var body = System.Text.Json.Nodes.JsonNode.Parse(error)!.AsObject();
            var refusalCode = body["code"]?.GetValue<string>();
            Assert.True(refusalCode is RefusalCodes.ProjectRefused or RefusalCodes.ProjectBusy, $"{name} exit {code}: {error}");
            if (body["detail"]?["storeUpgraded"]?.GetValue<string>() == "true") sawUpgraded = true;
        }
        Assert.True(sawUpgraded, $"Expected one open to report storeUpgraded=true. first={firstErr} second={secondErr}");
        AssertEverything(expected);
    }

    [Fact]
    public async Task ARealProcessKilledMidRestoreNeverReadsAsNoStoreAndRecovers()
    {
        Open();
        var made = StoreBackupCommand.Backup(new StoreBackupRequest(FwData), Actor.Person("test"));
        Assert.True(made.Succeeded, made.Refusal?.Message);
        var expected = Counts(Store);
        StoreFiles.Quiesce(Store);
        var reached = Path.Combine(_root, "restore-old-store-moved.reached");
        var start = CliProcess.Start(IsolatedRunner.Options(Path.Combine(_root, "wr")), "store", "restore",
            made.Value!.BackupDirectory, "--project", FwData);
        CliProcess.UnderFaultHost(start, "--no-runner", "--hold-at-restore-step", "old-store-moved", reached);
        using var child = TestChildren.Start(start);
        await Wait.UntilAsync(() => File.Exists(reached) || child.HasExited, "the restore to reach old-store-moved",
            timeout: TimeSpan.FromSeconds(90));
        if (child.HasExited)
        {
            await Wait.Bound(child.Exited, "the exited restore to finish draining");
            Assert.Fail($"The restore exited with {child.ExitCode} before old-store-moved: {await child.Output} {await child.Error}");
        }
        Assert.True(child.Stop(), $"The killed restore (process {child.Id}) did not stop.");
        Assert.False(File.Exists(Store));

        var read = Backlog();
        Assert.Equal(RefusalCodes.StoreOtherVersion, read.Refusal?.Code);
        Assert.Contains("motif store restore '" + made.Value.BackupDirectory, read.Refusal!.Message, StringComparison.Ordinal);

        var again = StoreBackupCommand.Restore(new StoreRestoreRequest(FwData, made.Value.BackupDirectory));
        Assert.True(again.Succeeded, again.Refusal?.Message);
        AssertEverything(expected);
    }

    [Fact]
    public void RenderingAnUpgradedStoreWithoutAPreviousSchemaAvoidsAQuestionMark()
    {
        var text = SIL.Motif.Projection.Rendering.ProjectionTextRenderer.Render(
            new ProjectSummaryProjection("sample", 0)
            {
                Store = new StoreOpenState(StoreOpenState.Upgraded, null, MotifSchema.CurrentSchema),
            });

        Assert.DoesNotContain("schema ?", text, StringComparison.Ordinal);
        Assert.Contains($"upgraded to schema {MotifSchema.CurrentSchema} (previous schema unavailable)", text, StringComparison.Ordinal);
    }

    private async Task KillOpenAt(string step)
    {
        var start = CliProcess.Start(IsolatedRunner.Options(Path.Combine(_root, "wr")), "open", FwData, "--delete-saved-results", "--json");
        var reached = Path.Combine(_root, step + ".reached");
        CliProcess.UnderFaultHost(start, "--no-runner", "--hold-at-store-step", step, reached);
        using var child = TestChildren.Start(start);
        await Wait.UntilAsync(() => File.Exists(reached) || child.HasExited, "the open to reach " + step,
            timeout: TimeSpan.FromSeconds(90));
        if (child.HasExited)
        {
            await Wait.Bound(child.Exited, "the exited open to finish draining");
            Assert.Fail($"The open exited with {child.ExitCode} before {step}: {await child.Output} {await child.Error}");
        }
        Assert.True(child.Stop(), $"The killed open (process {child.Id}) did not stop.");
    }

    // The fixture's short Proposal ids cannot be listed, so the Backlog item loses its link to one.
    private static void Seed(string store, ProjectLocator project)
    {
        Create(store, project);
        using var db = OlderStoreFixture.Open(store);
        Execute(db, "DELETE FROM BacklogLinks;");
    }

    // Only a current store can be backed up, so the older one is made again after the backup.
    private string BackupThenOlderStore()
    {
        Open();
        var backup = StoreBackupCommand.Backup(new StoreBackupRequest(FwData), Actor.Person("test"));
        Assert.True(backup.Succeeded, backup.Refusal?.Message);
        StoreFiles.Quiesce(Store);
        StoreFiles.DeleteWithSidecars(Store);
        Seed(Store, Project);
        StoreFiles.Quiesce(Store);
        return backup.Value!.BackupDirectory;
    }

    private void Open() => MotifDatabase.OpenOwned(Store, Project, MotifSchema.CurrentSchema, new Version(1, 0)).Dispose();

    private CommandOutcome<IReadOnlyList<BacklogItemRow>> Backlog() => ProjectStoreCommand.ReadExisting(FwData,
        CommandOutcome<IReadOnlyList<BacklogItemRow>>.Success([]),
        (database, _) => CommandOutcome<IReadOnlyList<BacklogItemRow>>.Success(new BacklogRepository(database).AllItems()));

    private CommandOutcome<StoreOpenState> ProposalCommandsOpen() =>
        ProjectStoreCommand.OpenAndUpgradeStore(FwData, MotifProductVersion.CurrentText, deleteSavedResults: true);

    // Every read before the upgrade is finished either shows the declarations or says to run motif open.
    private void AssertNeverAbsent(IReadOnlyDictionary<string, long> expected)
    {
        var read = Backlog();
        if (read.Succeeded) Assert.Equal(expected["BacklogItems"], read.Value!.Count);
        else
        {
            Assert.Equal(RefusalCodes.StoreOtherVersion, read.Refusal!.Code);
            Assert.Contains("motif open", read.Refusal.Message, StringComparison.Ordinal);
        }
    }

    private void AssertEverything(IReadOnlyDictionary<string, long> expected)
    {
        Assert.Equal(expected, Counts(Store));
        Assert.False(File.Exists(Pending));
        var read = Backlog();
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(expected["BacklogItems"], read.Value!.Count);
    }

    // What an upgrade nothing interrupted carries, taken on a second copy of the same old store.
    private IReadOnlyDictionary<string, long> UpgradedCounts()
    {
        var folder = Path.Combine(_root, "reference");
        Directory.CreateDirectory(folder);
        var store = Path.Combine(folder, "project.motif.db");
        var project = new ProjectLocator(Path.Combine(folder, "project.fwdata"), "project");
        Seed(store, project);
        StoreFiles.Quiesce(store);
        MotifDatabase.OpenOwned(store, project, MotifSchema.CurrentSchema, new Version(1, 0)).Dispose();
        var counts = Counts(store);
        Assert.True(counts["Proposals"] > 0 && counts["BacklogItems"] > 0);
        return counts;
    }

    private static SortedDictionary<string, long> Counts(string store)
    {
        StoreFiles.Quiesce(store);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = store, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in StoreCarry.KeptTables.Where(table => table != "MotifStoreIdentity"))
            counts[table] = Scalar(db, $"SELECT COUNT(*) FROM \"{table}\";");
        return counts;
    }
}
