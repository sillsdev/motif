using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.WritingSystems;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProgressQueryTests(
    PristineProjectFixture pristine,
    ProgressQueryTests.SharedProgressFixture shared)
    : IClassFixture<ProgressQueryTests.SharedProgressFixture>, IDisposable
{
    public sealed class SharedProgressFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-progress-snap-");
        private readonly TestTempDirectory _workRoot = TestTempDirectory.Create("motif-progress-work-");
        private readonly string _workProjectDir;
        private readonly string _workManagedDir;
        private string? _fwDataFileName;
        private string? _pristineCapturedDir;
        private string? _approvalPreCaptureDir;
        private string? _approvalCapturedDir;
        private string? _preparedApprovalDir;
        private PreparedApprovalInfo? _approvalInfo;

        internal sealed record PreparedApprovalInfo(
            string Proposal,
            string WritingSystem,
            Guid AnalysedWordformId,
            Guid ApprovedAnalysisId,
            Guid OtherWordformId);

        public string ManagedRoot => _workManagedDir;

        public SharedProgressFixture()
        {
            try
            {
                _workProjectDir = Path.Combine(_workRoot.FullName, "project");
                _workManagedDir = Path.Combine(_workRoot.FullName, "managed");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string RestorePristineCaptured(PristineProjectFixture pristine)
        {
            EnsurePristineCaptured(pristine);
            return RestoreSnapshot(_pristineCapturedDir!);
        }

        internal (string Path, PreparedApprovalInfo Info) RestoreApprovalPreCapture(PristineProjectFixture pristine)
        {
            EnsureApprovalSnapshots(pristine);
            return (RestoreSnapshot(_approvalPreCaptureDir!), _approvalInfo!);
        }

        internal string RestoreApprovalCaptured(PristineProjectFixture pristine)
        {
            EnsureApprovalSnapshots(pristine);
            return RestoreSnapshot(_approvalCapturedDir!);
        }

        internal (string Path, PreparedApprovalInfo Info) RestorePreparedApproval(PristineProjectFixture pristine)
        {
            EnsureApprovalSnapshots(pristine);
            return (RestoreSnapshot(_preparedApprovalDir!), _approvalInfo!);
        }

        private void EnsurePristineCaptured(PristineProjectFixture pristine)
        {
            if (_pristineCapturedDir is not null) return;
            var path = SeedFreshWorkProject(pristine);
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _workManagedDir);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var target = Path.Combine(_snapshotRoot.FullName, "pristine-captured");
            SnapshotWorkspaceAtomic(target);
            _pristineCapturedDir = target;
        }

        private void EnsureApprovalSnapshots(PristineProjectFixture pristine)
        {
            if (_preparedApprovalDir is not null) return;
            var path = SeedFreshWorkProject(pristine);
            SeededText text;
            string writingSystem;
            using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            {
                text = SeededProject.SeedText(cache, pristine.Seed);
                var ws = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.First();
                writingSystem = ws.Id;
                ws.CharacterSets.Clear();
                var main = new CharacterSetDefinition("main");
                foreach (var character in "abcdefghijklmnopqrstuvwxyz") main.Characters.Add(character.ToString());
                ws.CharacterSets.Add(main);
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(text.ApprovedAnalysisId);
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
                    () => cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.noopinion));
                new FwDataProjectLoader().SavePrivate(cache);
            }
            var preCapture = Path.Combine(_snapshotRoot.FullName, "approval-pre-capture");
            SnapshotWorkspaceAtomic(preCapture);
            _approvalPreCaptureDir = preCapture;

            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _workManagedDir);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var approvalCaptured = Path.Combine(_snapshotRoot.FullName, "approval-captured");
            SnapshotWorkspaceAtomic(approvalCaptured);
            _approvalCapturedDir = approvalCaptured;

            var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
            Assert.True(pending.Succeeded, pending.Refusal?.Message);
            var staged = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", pending.Value!.Revision,
                new ChangeIntent("identity-approve", AnalysisChangeKinds.Approve,
                    CanonicalId.FromGuid(text.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
                    StoredAnalysisId: CanonicalId.FromGuid(text.ApprovedAnalysisId).Value)), TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            DraftRationale.Author(path, PendingChanges.DraftName, "Approve a reading", "The reading is supported.");
            var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", PendingChanges.DraftName));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            var measured = DryRunJobRunner.Run(path, "1.0", finalized.Value!.ProposalId);
            Assert.True(measured.Succeeded, measured.Refusal?.Message);

            var prepared = Path.Combine(_snapshotRoot.FullName, "prepared-approval");
            SnapshotWorkspaceAtomic(prepared);
            _approvalInfo = new PreparedApprovalInfo(
                finalized.Value.ProposalId,
                writingSystem,
                text.AnalysedWordformId,
                text.ApprovedAnalysisId,
                text.UnanalysedWordformId);
            _preparedApprovalDir = prepared;
        }

        private string SeedFreshWorkProject(PristineProjectFixture pristine)
        {
            var pristineFile = pristine.CopyProjectFile();
            var pristineDir = Path.GetDirectoryName(pristineFile)!;
            _fwDataFileName = Path.GetFileName(pristineFile);
            ResetDirectory(_workProjectDir);
            ResetDirectory(_workManagedDir);
            CopyDirectory(pristineDir, _workProjectDir);
            Directory.CreateDirectory(_workManagedDir);
            return Path.Combine(_workProjectDir, _fwDataFileName);
        }

        private void SnapshotWorkspaceAtomic(string targetDir)
        {
            QuiesceAndCheckpoint(_workProjectDir);
            QuiesceAndCheckpoint(_workManagedDir);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                Directory.CreateDirectory(stagingDir);
                CopyDirectory(_workProjectDir, Path.Combine(stagingDir, "project"));
                if (Directory.Exists(_workManagedDir))
                    CopyDirectory(_workManagedDir, Path.Combine(stagingDir, "managed"));
                else
                    Directory.CreateDirectory(Path.Combine(stagingDir, "managed"));
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private string RestoreSnapshot(string snapshotDir)
        {
            var projectSnapshot = Path.Combine(snapshotDir, "project");
            var managedSnapshot = Path.Combine(snapshotDir, "managed");
            ResetDirectory(_workProjectDir);
            ResetDirectory(_workManagedDir);
            DeleteOrphanSidecarsForSnapshot(projectSnapshot, _workProjectDir);
            DeleteOrphanSidecarsForSnapshot(managedSnapshot, _workManagedDir);
            CopyDirectory(projectSnapshot, _workProjectDir);
            CopyDirectory(managedSnapshot, _workManagedDir);
            return Path.Combine(_workProjectDir, _fwDataFileName!);
        }

        private static void ResetDirectory(string path)
        {
            QuiesceAllDatabases(path);
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }

        private static void DeleteOrphanSidecarsForSnapshot(string snapshotDir, string destDir)
        {
            if (!Directory.Exists(snapshotDir)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var sourceDb in Directory.EnumerateFiles(snapshotDir, pattern, SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(snapshotDir, sourceDb);
                    StoreFiles.DeleteOrphanSidecars(Path.Combine(destDir, relative));
                }
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    StoreFiles.Quiesce(databasePath);
                    if (!File.Exists(databasePath)) continue;
                    if (databasePath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase))
                        MotifDatabase.CheckpointHeldExclusively(databasePath);
                    else
                        CheckpointMachineDatabase(databasePath);
                }
        }

        private static void CheckpointMachineDatabase(string databasePath)
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = databasePath,
                       Mode = SqliteOpenMode.ReadWrite,
                       Pooling = false,
                       DefaultTimeout = 30,
                   }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = command.ExecuteReader();
                // Columns: busy, log frames, checkpointed frames; the last two are -1 outside WAL mode.
                if (!reader.Read() || reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0)
                    throw new IOException($"SQLite checkpoint remained busy for {databasePath}.");
            }
            StoreFiles.Quiesce(databasePath);
        }

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var databasePath in paths)
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (IsSkippedCopyFile(file)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
            }
        }

        private static bool IsSkippedCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_workRoot.FullName);
            QuiesceAllDatabases(_snapshotRoot.FullName);
            _workRoot.Dispose();
            _snapshotRoot.Dispose();
        }
    }

    private readonly TestTempDirectory _temp = TestTempDirectory.Create("motif-progress-tests-");
    private string _root => _temp.FullName;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void MissingProjectionIsARefusal()
    {
        var path = pristine.CopyProjectFile();
        var result = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.Equal("progress.index-not-ready", result.Refusal?.Code);
    }

    [Fact]
    public void CapturePagesDeduplicatesScopeAndRejectsAnOldCursorWithoutChangingTheProject()
    {
        var path = pristine.CopyProjectFile();
        Guid first;
        Guid second;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            first = SeededProject.SeedText(cache, pristine.Seed).TextId;
            second = SeededProject.SeedText(cache, pristine.Seed).TextId;
            new FwDataProjectLoader().SavePrivate(cache);
        }
        Capture(path);
        var before = SHA256.HashData(File.ReadAllBytes(path));
        var all = new ProgressScope("texts");
        var summary = ProgressQuery.Query(new ProgressRequest(path, all));
        Assert.True(summary.Succeeded, summary.Refusal?.Message);
        Assert.Equal(2, summary.Value!.Totals!.Passages);
        Assert.Null(summary.Value.Totals.Tokens.ParserGuess);
        Assert.Null(summary.Value.Checked);
        Assert.False(summary.Value.ChangedSince.Complete);
        var one = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts", [first, first])));
        Assert.True(one.Succeeded, one.Refusal?.Message);
        Assert.Equal(1, one.Value!.Totals!.Passages);
        var page = ProgressQuery.Query(new ProgressRequest(path, all, "passages", 1));
        Assert.True(page.Succeeded, page.Refusal?.Message);
        Assert.Single(page.Value!.Rows);
        Assert.NotNull(page.Value.NextCursor);
        var next = ProgressQuery.Query(new ProgressRequest(path, all, "passages", 1, page.Value.NextCursor));
        Assert.True(next.Succeeded, next.Refusal?.Message);
        Assert.Single(next.Value!.Rows);
        Assert.NotEqual(page.Value.Rows[0].Id, next.Value.Rows[0].Id);
        Assert.Contains(next.Value.Rows[0].Id, new[] { first, second });
        var wrongFilter = ProgressQuery.Query(new ProgressRequest(path, all, "passages", 1,
            page.Value.NextCursor, "progress/other"));
        Assert.Equal("paging.invalid", wrongFilter.Refusal?.Code);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));

        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            SeededProject.SeedText(cache, pristine.Seed);
            new FwDataProjectLoader().SavePrivate(cache);
        }
        Capture(path);
        var old = ProgressQuery.Query(new ProgressRequest(path, all, "passages", 1, page.Value.NextCursor));
        Assert.Equal("progress.revision-changed", old.Refusal?.Code);
    }

    [Fact]
    public void PendingPublicationNeverReturnsOldCountsAsCurrent()
    {
        var path = shared.RestorePristineCaptured(pristine);
        var marked = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ProgressState SET PendingReceiptId = 'receipt/pending' WHERE Id = 1;";
            command.ExecuteNonQuery();
            return CommandOutcome<string>.Success("marked");
        });
        Assert.True(marked.Succeeded, marked.Refusal?.Message);
        var result = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.Equal("progress.index-not-ready", result.Refusal?.Code);
        Capture(path, shared.ManagedRoot);
        Assert.True(ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts"))).Succeeded);
    }

    [Fact]
    public void DurableApplyPublishesWithoutACurrentBaseline()
    {
        var path = shared.RestoreApprovalCaptured(pristine);
        var before = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(before.Succeeded, before.Refusal?.Message);
        var proposal = ApplyReconciliationTests.CreateMeasuredProposal(path, "progress-apply",
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, SeededProject.FirstGloss + " progress");

        var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Contains("The Baseline is now stale", applied.Value!.ResultNote, StringComparison.Ordinal);
        Assert.Contains("baseline capture", applied.Value.ResultNote, StringComparison.Ordinal);
        Assert.Equal("baseline.missing", TextInventoryQuery.Query(new TextInventoryRequest(path)).Refusal?.Code);
        var after = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.True(after.Value!.Freshness.JudgementsCurrent);
        Assert.NotEqual(before.Value!.Revision, after.Value.Revision);
        Assert.Equal(before.Value.Totals!.Tokens.Total, after.Value.Totals!.Tokens.Total);
    }

    [Fact]
    public void AppliedApprovalUpdatesTheChosenPlaces()
    {
        var (path, info) = shared.RestoreApprovalPreCapture(pristine);
        var occurrenceReads = 0;
        try
        {
            TextWordsProjectionBuilder.BeforeOccurrenceRead.Value = () => occurrenceReads++;
            Capture(path, shared.ManagedRoot);
            Assert.True(occurrenceReads > 0);
        }
        finally { TextWordsProjectionBuilder.BeforeOccurrenceRead.Value = null; }
        var before = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.Equal(0, before.Value!.Totals!.Tokens.Approved);
        var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        Assert.True(pending.Succeeded, pending.Refusal?.Message);
        var staged = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", pending.Value!.Revision,
            new ChangeIntent("progress-approve", AnalysisChangeKinds.Approve,
                CanonicalId.FromGuid(info.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(info.ApprovedAnalysisId).Value)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        DraftRationale.Author(path, PendingChanges.DraftName, "Approve a reading", "The reading is supported.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var measured = DryRunJobRunner.Run(path, "1.0", finalized.Value!.ProposalId);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
        occurrenceReads = 0;
        var fingerprints = 0;
        try
        {
            TextWordsProjectionBuilder.BeforeOccurrenceRead.Value = () => occurrenceReads++;
            ProgressSourceIdentity.BeforeHash.Value = () => fingerprints++;
            var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", finalized.Value.ProposalId, TestActors.Person, Force: true));
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
        }
        finally
        {
            TextWordsProjectionBuilder.BeforeOccurrenceRead.Value = null;
            ProgressSourceIdentity.BeforeHash.Value = null;
        }
        Assert.Equal(0, occurrenceReads);
        Assert.Equal(2, fingerprints);
        var after = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.Equal(1, after.Value!.Totals!.Tokens.Approved);
        Assert.True(after.Value.Freshness.JudgementsCurrent);
    }

    [Fact]
    public void FreshApprovalRebuildsWhenProjectBytesChangedAtTheSameTimestamp()
    {
        var (path, proposal, _, otherWordform) = PrepareApproval();
        var capturedTime = File.GetLastWriteTimeUtc(path);
        var original = File.ReadAllBytes(path);
        var document = System.Text.Encoding.UTF8.GetString(original);
        var start = document.IndexOf($"<rt class=\"WfiWordform\" guid=\"{otherWordform:D}\"", StringComparison.OrdinalIgnoreCase);
        Assert.True(start >= 0);
        var end = document.IndexOf("</rt>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var record = document[start..end];
        var changed = record.Replace("<SpellingStatus val=\"0\" />", "<SpellingStatus val=\"2\" />", StringComparison.Ordinal);
        Assert.NotEqual(record, changed);
        var updated = System.Text.Encoding.UTF8.GetBytes(document[..start] + changed + document[end..]);
        Assert.Equal(original.Length, updated.Length);
        File.WriteAllBytes(path, updated);
        File.SetLastWriteTimeUtc(path, capturedTime);
        Assert.Equal(capturedTime, File.GetLastWriteTimeUtc(path));
        var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var result = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.True(result.Value!.Freshness.JudgementsCurrent);
        Assert.Equal(1, result.Value.Totals!.Tokens.Misspelled);
        Assert.Equal(1, result.Value.Totals.Tokens.Approved);
    }

    [Fact]
    public void ExemplarOnlyChangeIsStaleAndApprovalRebuildsEligibility()
    {
        var (path, proposal, writingSystem, _) = PrepareApproval();
        var before = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.Equal(2, before.Value!.Totals!.Tokens.Total);
        var fwdata = File.ReadAllBytes(path);
        var ldml = Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore", writingSystem + ".ldml");
        var document = System.Xml.Linq.XDocument.Load(ldml);
        var exemplar = document.Descendants().Single(element => element.Name.LocalName == "exemplarCharacters" &&
            element.Name.NamespaceName.Length == 0 && element.Attribute("type") is null);
        exemplar.Value = "[b-z]";
        document.Save(ldml);
        File.SetLastWriteTimeUtc(ldml, File.GetLastWriteTimeUtc(ldml).AddSeconds(5));
        Assert.Equal(fwdata, File.ReadAllBytes(path));
        var stale = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(stale.Succeeded, stale.Refusal?.Message);
        Assert.False(stale.Value!.Freshness.JudgementsCurrent);
        var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var after = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.True(after.Value!.Freshness.JudgementsCurrent);
        Assert.Equal(0, after.Value.Totals!.Tokens.Total);
        Assert.Equal(2, after.Value.Coverage.ExcludedPlaces);
    }

    [Fact]
    public void SidecarChangeBeforePublicationRemainsStaleUntilRefresh()
    {
        var (path, proposal, writingSystem, _) = PrepareApproval();
        try
        {
            ProposalCommands.BeforeProgressPublication.Value = () => ExcludeAFromExemplars(path, writingSystem);
            var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
        }
        finally { ProposalCommands.BeforeProgressPublication.Value = null; }
        var stale = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(!stale.Succeeded || !stale.Value!.Freshness.JudgementsCurrent);
        var reapplied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
        Assert.True(reapplied.Succeeded, reapplied.Refusal?.Message);
        var refreshed = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        Assert.True(refreshed.Value!.Freshness.JudgementsCurrent);
        Assert.Equal(0, refreshed.Value.Totals!.Tokens.Total);
        Assert.Equal(2, refreshed.Value.Coverage.ExcludedPlaces);
    }

    private static void ExcludeAFromExemplars(string path, string writingSystem)
    {
        var ldml = Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore", writingSystem + ".ldml");
        var document = System.Xml.Linq.XDocument.Load(ldml);
        var exemplar = document.Descendants().Single(element => element.Name.LocalName == "exemplarCharacters" &&
            element.Name.NamespaceName.Length == 0 && element.Attribute("type") is null);
        exemplar.Value = "[b-z]";
        document.Save(ldml);
        File.SetLastWriteTimeUtc(ldml, File.GetLastWriteTimeUtc(ldml).AddSeconds(5));
    }

    private (string Path, string Proposal, string WritingSystem, Guid OtherWordform) PrepareApproval()
    {
        var (path, info) = shared.RestorePreparedApproval(pristine);
        return (path, info.Proposal, info.WritingSystem, info.OtherWordformId);
    }

    [Fact]
    public void ApprovalPublicationWritesAndSerializesOnlyChangedTexts()
    {
        var path = pristine.CopyProjectFile();
        var changedId = Guid.NewGuid();
        var unchangedId = Guid.NewGuid();
        var word = Guid.NewGuid();
        var incidence = new ProgressIncidence(word, null, "en", "word", "unmeasured", "parser-evidence-unavailable", 1);
        var first = new ProgressText(changedId, "Changed", [incidence], new Dictionary<string, int>());
        var second = new ProgressText(unchangedId, "Unchanged", [incidence], new Dictionary<string, int>());
        var original = new ProgressProjection([first, second]);
        var updated = new ProgressProjection([first with { Incidence = [incidence with { Bucket = "approved", Reason = null }] }, second]);
        var serialized = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        var outcome = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            using (var connection = database.OpenConnection())
            using (var transaction = connection.BeginTransaction())
            {
                ProgressRepository.Publish(connection, transaction, original, "content/test", "judgement/test", DateTimeOffset.UtcNow);
                transaction.Commit();
            }
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TABLE Audit (Id TEXT); CREATE TRIGGER AuditUpdate AFTER UPDATE ON ProgressTexts " +
                    "BEGIN INSERT INTO Audit VALUES (new.TextId); END; " +
                    "UPDATE ProgressState SET PendingReceiptId = 'receipt/test' WHERE Id = 1;";
                command.ExecuteNonQuery();
            }
            try
            {
                ProgressRepository.TextSerialized.Value = id => serialized.Add(id);
                ProgressRepository.PublishApplied(database, updated, "receipt/test", DateTimeOffset.UtcNow, "content/test", original);
            }
            finally { ProgressRepository.TextSerialized.Value = null; }
            using var read = database.OpenConnection();
            using var query = read.CreateCommand();
            query.CommandText = "SELECT Id FROM Audit;";
            Assert.Equal(changedId.ToString("D"), query.ExecuteScalar());
            query.CommandText = "SELECT COUNT(*) FROM Audit;";
            Assert.Equal(1L, query.ExecuteScalar());
            return CommandOutcome<string>.Success("published");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal([changedId], serialized);
    }

    [Fact]
    public void AFailedSaveDoesNotPublishAProgressRevision()
    {
        var path = shared.RestorePristineCaptured(pristine);
        var before = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        var proposal = ApplyReconciliationTests.CreateMeasuredProposal(path, "progress-unsaved",
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, SeededProject.FirstGloss + " unsaved");
        try
        {
            using var _hook1 = ApplySaveCheck.Pause.Set(TimeSpan.FromMilliseconds(10));
            ProposalCommands.ApplyLoaderOverride.Value = static () => new SaveThatDoesNotLand();
            var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
            Assert.Equal("apply.not-saved", applied.Refusal?.Code);
        }
        finally
        {
            ProposalCommands.ApplyLoaderOverride.Value = null;
        }
        var after = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.Equal(before.Value!.Revision, after.Value!.Revision);
    }

    [Fact]
    public void ReceiptRecoveryPublishesOnceAfterAnInterruptedPublication()
    {
        var (path, info) = shared.RestorePreparedApproval(pristine);
        var proposal = info.Proposal;
        try
        {
            ProposalCommands.BeforeProgressPublication.Value = () => throw new IOException("Publication interrupted.");
            var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            Assert.Equal("progress.index-not-ready", ProgressQuery.Query(
                new ProgressRequest(path, new ProgressScope("texts"))).Refusal?.Code);
        }
        finally { ProposalCommands.BeforeProgressPublication.Value = null; }
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            SeededProject.SeedText(cache, pristine.Seed);
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var retry = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
        Assert.True(retry.Succeeded, retry.Refusal?.Message);
        Assert.True(retry.Value!.AlreadyApplied);
        var recovered = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.True(recovered.Succeeded, recovered.Refusal?.Message);
        Assert.True(recovered.Value!.Freshness.JudgementsCurrent);
        Assert.Equal(2, recovered.Value.Totals!.Passages);
        var again = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposal, TestActors.Person, Force: true));
        Assert.True(again.Succeeded, again.Refusal?.Message);
        var final = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts")));
        Assert.Equal(recovered.Value!.Revision, final.Value!.Revision);
    }

    private sealed class SaveThatDoesNotLand : FwDataProjectLoader
    {
        public override void Save(LcmCache cache) { }
    }

    private void Capture(string path, string? managedRoot = null)
    {
        var target = managedRoot ?? _root;
        Directory.CreateDirectory(target);
        var result = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), target);
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }
}
