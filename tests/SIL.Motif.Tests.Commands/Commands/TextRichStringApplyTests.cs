using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Generator;
using SIL.Motif.Generator.Manifest;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A person's rich-text edit of a sense's Definition, one writing system at a time, staged in the pending-changes Draft
/// and applied to a project built at run time with placeholder text (ADR 0002), then read back from the Baseline.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TextRichStringApplyTests(
    PristineProjectFixture pristine,
    TextRichStringApplyTests.SharedRichStringFixture shared)
    : IClassFixture<TextRichStringApplyTests.SharedRichStringFixture>
{
    public sealed class SharedRichStringFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-rich-string-snapshots-");
        private readonly string _workDir;
        private readonly string _snapshotDir;
        private string? _projectPath;
        private bool _built;

        public SharedRichStringFixture()
        {
            try
            {
                _workDir = _snapshotRoot.Combine("work");
                _snapshotDir = _snapshotRoot.Combine("base");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string RestoreProject(PristineProjectFixture pristine)
        {
            EnsureBuilt(pristine);
            RestoreDirectory(_snapshotDir, _workDir);
            return _projectPath!;
        }

        private void EnsureBuilt(PristineProjectFixture pristine)
        {
            if (_built) return;
            try
            {
                var copied = pristine.CopyProjectFile();
                var sourceDir = Path.GetDirectoryName(copied)!;
                var fwDataName = Path.GetFileName(copied);
                var projectDir = Path.Combine(_workDir, Path.GetFileName(sourceDir));
                ResetWorkDir(_workDir);
                CopyDirectory(sourceDir, projectDir);
                var projectPath = Path.Combine(projectDir, fwDataName);
                using (var cache = new FwDataProjectLoader().LoadPrivateCache(projectPath))
                {
                    SeededGdrs.Seed(cache);
                    var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId);
                    var en = cache.WritingSystemFactory.GetWsFromStr("en");
                    NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    {
                        var definition = TsStringUtils.MakeStrBldr();
                        definition.Replace(0, 0, "x", TsStringUtils.MakeProps(null, en));
                        definition.Replace(1, 1, "y", TsStringUtils.MakeProps("Emphasis", en));
                        sense.Definition.set_String(en, definition.GetString());
                    });
                    new FwDataProjectLoader().SavePrivate(cache);
                }
                Recaptured(projectPath);
                SnapshotDirectoryAtomic(_workDir, _snapshotDir);
                _projectPath = projectPath;
                _built = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_snapshotDir);
                _projectPath = null;
                _built = false;
                throw;
            }
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAndCheckpoint(sourceDir);
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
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

        private static void RestoreDirectory(string snapshotDir, string workDir)
        {
            var stores = CollectStorePaths(snapshotDir, workDir);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void ResetWorkDir(string workDir)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static HashSet<string> CollectStorePaths(string snapshotDir, string workDir)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pattern in new[] { "*.fwdata", "*.motif.db", "motif.db" })
            {
                foreach (var file in Directory.GetFiles(snapshotDir, pattern, SearchOption.AllDirectories))
                {
                    var projected = Path.Combine(workDir, Path.GetRelativePath(snapshotDir, file));
                    stores.Add(pattern == "*.fwdata" ? StorePathFor(projected) : projected);
                }
            }
            return stores;
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    StoreFiles.Quiesce(databasePath);
                    if (!File.Exists(databasePath)) continue;
                    if (databasePath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase))
                    {
                        MotifDatabase.CheckpointHeldExclusively(databasePath);
                        StoreFiles.Quiesce(databasePath);
                    }
                    else
                    {
                        CheckpointMachineDatabase(databasePath);
                    }
                }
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

        internal static void QuiesceAllDatabases(string root, HashSet<string>? collected = null)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var databasePath in paths)
                {
                    collected?.Add(databasePath);
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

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
            QuiesceAllDatabases(_snapshotRoot.FullName);
            _snapshotRoot.Dispose();
        }
    }

    private const string Definition = "LexSense.Definition";

    [Fact]
    public void ADefinitionEditedInTwoWritingSystemsWithACharacterStyleReadsBackWithItsFormatting()
    {
        var path = Project();
        var sense = Sense(path);
        var english = Alternative(sense, "en");
        var arabic = Alternative(sense, SeededProject.RightToLeftTag);
        Assert.Empty(arabic.Runs);

        var typed = english.Runs.Select(Carried).ToList();
        typed[0] = typed[0] with { Text = "x more " };
        typed.Add(new TextRun("bold", "en", Props: Bold));
        Staged(path, sense.Id, Edit(english, typed));
        Staged(path, sense.Id, Edit(arabic, [new TextRun("ar-x", SeededProject.RightToLeftTag, "Emphasis")]));
        Assert.Equal(2, PendingOperations(path));
        Applied(path);

        var after = Sense(path);
        var en = Alternative(after, "en");
        Assert.Equal("x more ybold", en.Text);
        Assert.Equal("Emphasis", en.Runs.Single(run => run.Text == "y").Style);
        Assert.Equal(new GdrIntProperty((int)FwTextPropVar.ktpvEnum, 1), en.Runs.Single(run => run.Text == "bold").Properties.Ints[(int)FwTextPropType.ktptBold]);
        var ar = Alternative(after, SeededProject.RightToLeftTag);
        Assert.Equal(("ar-x", "Emphasis"), (ar.Text, Assert.Single(ar.Runs).Style));
    }

    [Fact]
    public void AGdrTitleIsNotAnEditableRichStringField()
    {
        var payload = new TextRichStringPayload("CmPossibility.Name", "en", [new TextRun("title", "en")],
            new("", TextRunsDigest.Of([])));

        Assert.Throws<ContractParseException>(() => TextRichStringPayload.Parse(payload.ToJson()));
    }

    [Fact]
    public void ATitleEditCannotRenameAnUnrelatedPossibility()
    {
        var path = Project();
        string id;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            id = CanonicalId.FromGuid(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Guid).Value;
        var edit = new TextRichStringPayload("CmPossibility.Name", "en", [new TextRun("other", "en")],
            new("", TextRunsDigest.Of([])));

        var result = ProposalCommands.StageGdrMarkdown(path, new(id, [edit], null), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Refusal);
        Assert.Equal(0, PendingOperations(path));
    }

    [Fact]
    public void GeneratedPossibilityNamesNeedProofOfGdrOwnershipForTheProseExemption()
    {
        var target = CanonicalId.FromGuid(Guid.NewGuid());
        var operation = new OperationEnvelope(CanonicalId.Mint(), CmPossibilityNameOperationKinds.SetName,
            target: target, after: JsonSerializer.SerializeToElement(new { ws = "en", text = "name" }));
        var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0" }, CanonicalId.Mint(), [], [operation]);
        var effect = new ExpectedEffect(target, SnapshotFields.CmPossibilityName,
            new Dictionary<string, string>(), new Dictionary<string, string> { ["en"] = "name" });
        Assert.Null(ProseOnlyProposalReadiness.ExemptionFor(proposal, [effect], _ => false));
        Assert.NotNull(ProseOnlyProposalReadiness.ExemptionFor(proposal, [effect], _ => true));
    }

    [Fact]
    public void WholeRecordTitleAbstractAndDiscussionApplyThroughThePendingChangesDraft()
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var description = shown.DescriptionAlternatives.Single(item => item.WritingSystem == "en");
        TextRichStringPayload Edit(string field, RichStringAlternative before, string text) =>
            new(field, "en", [new TextRun(text, "en")], new(before.Text, before.Digest));
        var paragraph = shown.Discussion[1];
        var paragraphRuns = paragraph.Runs.Select(Carried).ToArray();
        paragraphRuns[0] = paragraphRuns[0] with { Text = "discussion-new" };
        var paragraphs = new TextParagraphsPayload("CmPossibility.Discussion",
            shown.Discussion.Select(item => item.Key).ToArray(),
            [new TextParagraphChange(1, paragraph.Key, paragraph.Style, paragraphRuns, new TextProps(
                paragraph.Properties.Ints.ToDictionary(item => item.Key, item => (item.Value.Variation, item.Value.Value)),
                paragraph.Properties.Strings.Where(item => item.Key != 133).ToDictionary(item => item.Key, item => item.Value)))],
            [], new Dictionary<string, TextParagraphExpected>
            {
                [paragraph.Key!] = new(string.Concat(paragraph.Runs.Select(run => run.Text)), paragraph.Style ?? "", TextRunsDigest.Of(paragraph))
            });
        var changes = new GdrMarkdownEdits(shown.Record.Id,
            [Edit("CmPossibility.Name", title, "title-new"), Edit("CmPossibility.Description", description, "abstract-new")], paragraphs);
        var staged = ProposalCommands.StageGdrMarkdown(path, changes, TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(3, PendingOperations(path));
        Assert.Contains(ReadDraft(path).Operations, operation => operation.Kind == CmPossibilityNameOperationKinds.SetName);

        var restored = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id,
            [new("CmPossibility.Name", "en", title.Runs.Select(Carried).ToArray(), new(title.Text, title.Digest)),
             new("CmPossibility.Description", "en", description.Runs.Select(Carried).ToArray(), new(description.Text, description.Digest))],
            new TextParagraphsPayload("CmPossibility.Discussion", shown.Discussion.Select(item => item.Key).ToArray(), [], [],
                new Dictionary<string, TextParagraphExpected>())), TestActors.Person);
        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(0, PendingOperations(path));
        staged = ProposalCommands.StageGdrMarkdown(path, changes, TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        Applied(path);

        var after = GdrQuery.ShowWhole(new GdrShowRequest(path, shown.Record.Id)).Value!;
        Assert.Equal("title-new", after.Record.Title);
        Assert.Equal("abstract-new", after.Record.Description);
        Assert.StartsWith("discussion-new", string.Concat(after.Discussion[1].Runs.Select(run => run.Text)));
    }

    [Fact]
    public void ATitleChangedInFieldWorksRefusesTheWholeRecordSaveByField()
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var description = shown.DescriptionAlternatives.Single(item => item.WritingSystem == "en");
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            var record = SeededGdrs.Records(cache).PossibilitiesOS[0];
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => record.Name.set_String(cache.DefaultAnalWs, "outside"));
            new FwDataProjectLoader().SavePrivate(cache);
        }
        TextRichStringPayload Edit(string field, RichStringAlternative before, string text) =>
            new(field, "en", [new TextRun(text, "en")], new(before.Text, before.Digest));

        var refused = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id,
            [Edit("CmPossibility.Name", title, "mine"), Edit("CmPossibility.Description", description, "other")], null), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("Name", refused.Refusal!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, PendingOperations(path));
    }

    [Fact]
    public void TitleRunsAreCombinedAndNormalizedBeforeTheGeneratedOperationApplies()
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var edit = new TextRichStringPayload("CmPossibility.Name", "en",
            [new TextRun("caf", "en"), new TextRun("é", "en")], new(title.Text, title.Digest));
        var staged = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id, [edit], null), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var operation = Assert.Single(ReadDraft(path).Operations);
        Assert.Equal(CmPossibilityNameOperationKinds.SetName, operation.Kind);
        Assert.Equal("cafe\u0301", operation.After!["text"].GetString());
        Applied(path);
        Assert.Equal("café", GdrQuery.ShowWhole(new GdrShowRequest(path, shown.Record.Id)).Value!.Record.Title.Normalize());
    }

    [Fact]
    public void ClearingATitleUsesTheGeneratedClearOperation()
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var edit = new TextRichStringPayload("CmPossibility.Name", "en", [], new(title.Text, title.Digest));
        var staged = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id, [edit], null), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(CmPossibilityNameOperationKinds.ClearName, Assert.Single(ReadDraft(path).Operations).Kind);
        Applied(path);
        Assert.Equal("", GdrQuery.ShowWhole(new GdrShowRequest(path, shown.Record.Id)).Value!.Record.Title);
    }

    [Fact]
    public void AChangedRecordLocationHasARegisteredRefusalCode()
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var edit = new TextRichStringPayload("CmPossibility.Name", "en", [new TextRun("new", "en")], new(title.Text, title.Digest));
        var result = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id, [edit], null,
            new GdrMarkdownIdentity(shown.Record.Abbreviation, shown.Record.ParentId, shown.Position + 1)), TestActors.Person);
        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.GdrRecordMoved, result.Refusal!.Code);
        Assert.Equal(0, PendingOperations(path));
    }

    [Fact]
    public void ATitleChangedAfterStagingIsRefusedAtApplyAfterRefresh()
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var edit = new TextRichStringPayload("CmPossibility.Name", "en", [new TextRun("mine", "en")], new(title.Text, title.Digest));
        Assert.True(ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id, [edit], null), TestActors.Person).Succeeded);
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            var record = SeededGdrs.Records(cache).PossibilitiesOS[0];
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => record.Name.set_String(cache.DefaultAnalWs, "outside"));
            new FwDataProjectLoader().SavePrivate(cache);
        }

        var refused = Apply(path);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.TextFieldStale, refused.Refusal!.Code);
        Assert.Contains("Name", refused.Refusal.Message, StringComparison.Ordinal);
        Recaptured(path);
        Assert.Equal(RefusalCodes.TextFieldStale, Apply(path).Refusal?.Code);
        Assert.Equal("outside", GdrQuery.ShowWhole(new GdrShowRequest(path, shown.Record.Id)).Value!.Record.Title);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalizedTitleApplyChecksTheOriginalTitleBeforeWritingAnyField(bool changedOutside)
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var description = shown.DescriptionAlternatives.Single(item => item.WritingSystem == "en");
        TextRichStringPayload Edit(string field, RichStringAlternative before, string text) =>
            new(field, "en", [new TextRun(text, "en")], new(before.Text, before.Digest));
        var staged = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id,
            [Edit("CmPossibility.Name", title, "mine"), Edit("CmPossibility.Description", description, "other")], null), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var version = MotifProductVersion.CurrentText;
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, version, PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        if (changedOutside)
        {
            using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
            var record = SeededGdrs.Records(cache).PossibilitiesOS[0];
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => record.Name.set_String(cache.DefaultAnalWs, "outside"));
            new FwDataProjectLoader().SavePrivate(cache);
        }
        if (changedOutside) Recaptured(path);
        var proposalId = finalized.Value!.ProposalId;
        var queued = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, version, proposalId));
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            runner.Start(path);
            await runner.WhenIdleAsync();
            var bound = JobCommands.WaitForDryRun(new WaitForDryRunRequest(path, version, proposalId,
                queued.Value!.JobId, TimeSpan.FromMinutes(2)));
            Assert.True(bound.Succeeded, bound.Refusal?.Message);
            var applied = PendingChangesWorkflow.Apply(new ApplyRequest(path, version, proposalId, TestActors.Person));
            if (changedOutside)
            {
                Assert.False(applied.Succeeded);
                Assert.Equal(RefusalCodes.TextFieldStale, applied.Refusal!.Code);
                Assert.Contains("Name", applied.Refusal.Message, StringComparison.Ordinal);
            }
            else
                Assert.True(applied.Succeeded, applied.Refusal?.Message);
        }
        finally
        {
            await runner.DisposeAsync();
        }
        Recaptured(path);
        var after = GdrQuery.ShowWhole(new GdrShowRequest(path, shown.Record.Id)).Value!;
        Assert.Equal(changedOutside ? "outside" : "mine", after.Record.Title);
        Assert.Equal(changedOutside ? shown.Record.Description : "other", after.Record.Description);
    }

    [Fact]
    public void RetryingAnAppliedTitleReturnsAlreadyAppliedWithoutWritingAgain()
    {
        var path = Project();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var edit = new TextRichStringPayload("CmPossibility.Name", "en", [new TextRun("mine", "en")],
            new(title.Text, title.Digest));
        var staged = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id, [edit], null), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var first = Apply(path);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var id = first.Value!.Receipt!.ProposalId;
        var before = File.ReadAllBytes(path);
        long ReceiptCount()
        {
            using var database = ProjectMotifDatabase.Open(path);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", id);
            return (long)command.ExecuteScalar()!;
        }
        Assert.Equal(1, ReceiptCount());

        var retry = PendingChangesWorkflow.Apply(new ApplyRequest(path, MotifProductVersion.CurrentText, id, TestActors.Person, true));

        Assert.True(retry.Succeeded, retry.Refusal?.Code + ": " + retry.Refusal?.Message);
        Assert.True(retry.Value!.Receipt!.AlreadyApplied);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(1, ReceiptCount());
    }

    [Fact]
    public void AStringFieldTakesNoWritingSystemAndIsWritten()
    {
        var path = Project();
        var id = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;

        Staged(path, id, new TextRichStringPayload("LexSense.Source", null, [new TextRun("src", "en", Props: Bold)], new("", TextRunsDigest.Of([]))));
        Applied(path);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var source = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId).Source;
        Assert.Equal("src", source.Text);
        Assert.Equal(1, source.get_Properties(0).GetIntPropValues((int)FwTextPropType.ktptBold, out _));
    }

    [Fact]
    public void ACharacterStyleTheProjectLacksIsRefusedAtStagingNamingTheStyle()
    {
        var path = Project();
        var id = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;

        var refused = ProposalCommands.StageTextRichString(new StageTextRichStringRequest(path, id,
            new TextRichStringPayload("LexSense.Source", null, [new TextRun("src", "en", "No Such Style")], new("", TextRunsDigest.Of([])))), TestActors.Person);

        Assert.Equal(RefusalCodes.TextStyleUnknown, refused.Refusal?.Code);
        Assert.Equal(("No Such Style", "character"), (refused.Refusal!.Facts["style"], refused.Refusal.Facts["styleKind"]));
        Assert.Equal(0, PendingOperations(path));
    }

    [Fact]
    public void ADraftStartedByATextEditIsLabelledAsThePersonsChanges()
    {
        var path = Project();
        var id = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;

        Staged(path, id, new TextRichStringPayload("LexSense.Source", null, [new TextRun("src", "en")], new("", TextRunsDigest.Of([]))));

        var draft = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
            (database, _) => CommandOutcome<ProposalRecord>.Success(new ProposalRepository(database).FindPendingChangesDraft()!)).Value!;
        Assert.Equal("Your changes", ProposalCommands.DeserializeDraft(draft.ProposalJson!).Label);
        Assert.Equal("Changes you made in Motif.", draft.Rationale);
    }

    [Fact]
    public void ALaterSessionUpdatesTheOperationKeepingTheFirstStartAndAnEditBackToTheStartLeavesTheDraft()
    {
        var path = Project();
        var sense = Sense(path);
        var english = Alternative(sense, "en");

        Staged(path, sense.Id, Edit(english, [new TextRun("first", "en")]));
        var second = Staged(path, sense.Id, Edit(english, [new TextRun("second", "en")]));

        var operation = Assert.Single(second.Operations);
        Assert.Equal(TextRichStringOperationKinds.Set, operation.Kind);
        var pending = ProposalCommands.PendingTextRichString(new TextRichStringFieldRequest(path, sense.Id, Definition, "en")).Value!.RichString!;
        Assert.Equal(("second", english.Text, english.Digest), (pending.Text, pending.Expected.Text, pending.Expected.Runs));
        Assert.Equal(0, Staged(path, sense.Id, Edit(english, english.Runs.Select(Carried).ToArray())).OperationCount);
    }

    [Fact]
    public void AFormattingOnlyEditIsStagedAndApplied()
    {
        var path = Project();
        var english = Alternative(Sense(path), "en");
        var unstyled = english.Runs.Select(Carried).Select(run => run with { CharacterStyle = null }).ToArray();

        Assert.Equal(1, Staged(path, Sense(path).Id, Edit(english, unstyled)).OperationCount);
        Applied(path);

        var after = Alternative(Sense(path), "en");
        Assert.Equal(english.Text, after.Text);
        Assert.All(after.Runs, run => Assert.Null(run.Style));
    }

    public static TheoryData<string> FieldWorksChanges => ["text", "format"];

    [Theory]
    [MemberData(nameof(FieldWorksChanges))]
    public void AFieldWorksChangeToTheAlternativeAfterStagingHoldsTheApplyAndKeepsTheDraft(string change)
    {
        var path = Project();
        var sense = Sense(path);
        Staged(path, sense.Id, Edit(Alternative(sense, "en"), [new TextRun("mine", "en")]));
        InFieldWorks(path, (cache, item) =>
        {
            var en = cache.WritingSystemFactory.GetWsFromStr("en");
            if (change == "text")
            {
                item.Definition.set_String(en, TsStringUtils.MakeString("fw", en));
                return;
            }
            var bold = item.Definition.get_String(en).GetBldr();
            bold.SetIntPropValues(0, 1, (int)FwTextPropType.ktptBold, (int)FwTextPropVar.ktpvEnum, 1);
            item.Definition.set_String(en, bold.GetString());
        });

        var refused = AppliedAfterRefresh(path);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.TextFieldStale, refused.Refusal!.Code);
        Assert.Equal((sense.Id, Definition, "en"), (refused.Refusal.Facts!["owner"], refused.Refusal.Facts["field"], refused.Refusal.Facts["ws"]));
        Assert.Equal(1, PendingOperations(path));
        Assert.NotEqual("mine", Alternative(Sense(path), "en").Text);
    }

    [Fact]
    public void AFieldWorksChangeToAnotherWritingSystemIsNotDrift()
    {
        var path = Project();
        var sense = Sense(path);
        Staged(path, sense.Id, Edit(Alternative(sense, "en"), [new TextRun("mine", "en")]));
        InFieldWorks(path, (cache, item) =>
        {
            var ar = cache.WritingSystemFactory.GetWsFromStr(SeededProject.RightToLeftTag);
            item.Definition.set_String(ar, TsStringUtils.MakeString("fw-ar", ar));
        });
        Assert.Equal(RefusalCodes.ChangeRefreshRequired, Apply(path).Refusal?.Code);
        Recaptured(path);

        Applied(path);

        var after = Sense(path);
        Assert.Equal(("mine", "fw-ar"), (Alternative(after, "en").Text, Alternative(after, SeededProject.RightToLeftTag).Text));
    }

    [Fact]
    public void DiscardingTakesOnlyThatWritingSystemsEditOutOfTheDraft()
    {
        var path = Project();
        var sense = Sense(path);
        Staged(path, sense.Id, Edit(Alternative(sense, "en"), [new TextRun("mine", "en")]));
        Staged(path, sense.Id, Edit(Alternative(sense, SeededProject.RightToLeftTag), [new TextRun("ar-x", SeededProject.RightToLeftTag)]));
        var request = new TextRichStringFieldRequest(path, sense.Id, Definition, "en");

        Assert.Equal("mine", ProposalCommands.PendingTextRichString(request).Value!.RichString!.Text);
        var discarded = ProposalCommands.DiscardTextRichString(request, TestActors.Person);
        Assert.True(discarded.Succeeded, discarded.Refusal?.Message);

        Assert.Null(ProposalCommands.PendingTextRichString(request).Value!.RichString);
        Assert.Equal(1, PendingOperations(path));
    }

    [Fact]
    public void ARichStringEditAndTheGeneratedKindCannotBothEditOneAlternative()
    {
        var target = CanonicalId.Mint();
        var richString = Operation(TextRichStringOperationKinds.Set, target,
            new TextRichStringPayload(Definition, "en", [new TextRun("x", "en")], new("", TextRunsDigest.Of([]))).ToJson());
        var generated = Operation("lexical/lexSense/setDefinition", target, JsonSerializer.SerializeToElement(new { ws = "en", text = "y" }));
        var otherWs = Operation("lexical/lexSense/setDefinition", target, JsonSerializer.SerializeToElement(new { ws = "fr", text = "y" }));

        Assert.Equal(OperationSlotRegistry.Resolve(richString), OperationSlotRegistry.Resolve(generated));
        Assert.NotEqual(OperationSlotRegistry.Resolve(richString), OperationSlotRegistry.Resolve(otherWs));
    }

    [Fact]
    public void TheEditableFieldsAreTheInventorysStringFieldsTheParserNeverReadsLessThoseOtherKindsOwn()
    {
        var rows = ManifestTsvParser.Parse(RepoPaths.DefaultManifestPath())
            .Where(row => row.Scope == "in" && row.Kind == "basic" && row.Sig is "String" or "MultiString").ToArray();
        string[] ownedElsewhere = ["StTxtPara.Contents", "WfiMorphBundle.Form", "RnGenericRec.Title"];
        var expected = rows.Where(row => row.HcReferenced == "no" && row.HcReachable == "no" && row.Verbs.Split('|').Contains("set"))
            .Select(row => $"{row.Class}.{row.Field}").Except(ownedElsewhere).Order().ToArray();

        string[] addedForRecordFiles = ["CmDomainQ.ExampleSentences"];
        Assert.Equal(expected.Concat(addedForRecordFiles).Order(), TextRichStringFields.Names.Order());
        Assert.All(rows.Where(row => TextRichStringFields.Names.Contains($"{row.Class}.{row.Field}")),
            row => Assert.Equal(row.Sig == "MultiString", TextRichStringFields.IsMultiString($"{row.Class}.{row.Field}")));
        Assert.Contains("PhEnvironment.StringRepresentation", rows.Select(row => $"{row.Class}.{row.Field}"));
    }

    [Theory]
    [InlineData("{\"field\":\"LexSense.Gloss\",\"ws\":\"en\",\"runs\":[],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    [InlineData("{\"field\":\"PhEnvironment.StringRepresentation\",\"runs\":[],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    [InlineData("{\"field\":\"MoAdhocProhibGr.Description\",\"ws\":\"en\",\"runs\":[],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    [InlineData("{\"field\":\"LexSense.Definition\",\"runs\":[],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    [InlineData("{\"field\":\"LexSense.Source\",\"ws\":\"en\",\"runs\":[],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    [InlineData("{\"field\":\"LexSense.Definition\",\"ws\":\"en\",\"runs\":[]}")]
    [InlineData("{\"field\":\"LexSense.Definition\",\"ws\":\"en\",\"runs\":[],\"expected\":{\"text\":\"\"}}")]
    [InlineData("{\"field\":\"LexSense.Definition\",\"ws\":\"en\",\"runs\":[],\"expected\":{\"text\":\"\",\"runs\":\"\"},\"extra\":1}")]
    [InlineData("{\"field\":\"LexSense.Definition\",\"ws\":\"en\",\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"ints\":{\"2\":[0,7]}}],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    [InlineData("{\"field\":\"LexSense.Definition\",\"ws\":\"en\",\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"ints\":{\"50\":[0,1]}}],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    [InlineData("{\"field\":\"LexSense.Definition\",\"ws\":\"en\",\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"strings\":{\"133\":\"Emphasis\"}}],\"expected\":{\"text\":\"\",\"runs\":\"\"}}")]
    public void AMalformedPayloadIsRefused(string payload)
    {
        using var document = JsonDocument.Parse(payload);

        var refused = Assert.ThrowsAny<ContractParseException>(() => TextRichStringPayload.Parse(document.RootElement));
        Assert.Contains(TextRichStringOperationKinds.Set, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARichStringEditOfAnAlternativeTheDraftAlreadyEditsWithTheGeneratedKindIsRefused()
    {
        var path = Project();
        var sense = Sense(path);
        Staged(path, sense.Id, Edit(Alternative(sense, SeededProject.RightToLeftTag), [new TextRun("ar-x", SeededProject.RightToLeftTag)]));
        EditDraft(path, draft => draft.Operations.Add(Generated(sense.Id, "en")));

        var staged = ProposalCommands.StageTextRichString(new StageTextRichStringRequest(path, sense.Id,
            Edit(Alternative(sense, "en"), [new TextRun("mine", "en")])), TestActors.Person);

        Assert.False(staged.Succeeded);
        Assert.Contains("slot", staged.Refusal!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, PendingOperations(path));
    }

    [Fact]
    public void AnOperationThatWaitedOnAReplacedEditWaitsOnWhatThatEditWaitedOn()
    {
        var path = Project();
        var sense = Sense(path);
        var english = Alternative(sense, "en");
        Staged(path, sense.Id, Edit(english, [new TextRun("first", "en")]));
        var replaced = ReadDraft(path).Operations.Single().OperationId;
        var waiting = Generated(CanonicalId.FromGuid(pristine.Seed.SecondSenseId).Value, "en");
        waiting.DependsOn.Add(replaced);
        EditDraft(path, draft => draft.Operations.Add(waiting));

        Staged(path, sense.Id, Edit(english, [new TextRun("second", "en")]));

        var kept = ReadDraft(path).Operations.Single(operation => operation.OperationId == waiting.OperationId);
        Assert.DoesNotContain(replaced, kept.DependsOn);
        Assert.Equal(2, PendingOperations(path));
    }

    [Fact]
    public void ReplacingOrDiscardingOneWritingSystemsEditKeepsTheOthersProvenance()
    {
        var path = Project();
        var sense = Sense(path);
        Staged(path, sense.Id, Edit(Alternative(sense, "en"), [new TextRun("first", "en")]));
        Staged(path, sense.Id, Edit(Alternative(sense, SeededProject.RightToLeftTag), [new TextRun("ar-x", SeededProject.RightToLeftTag)]));
        var arabic = ReadDraft(path).Operations.Single(operation => operation.After["ws"].GetString() == SeededProject.RightToLeftTag).OperationId;

        Staged(path, sense.Id, Edit(Alternative(sense, "en"), [new TextRun("second", "en")]));
        Assert.Contains(arabic, ProvenanceOperationIds(path));
        Assert.True(ProposalCommands.DiscardTextRichString(new TextRichStringFieldRequest(path, sense.Id, Definition, "en"), TestActors.Person).Succeeded);

        Assert.Equal([arabic], ProvenanceOperationIds(path));
    }

    [Fact]
    public void AnEditBackToTheStartIsNoEditWhateverItsNormalization()
    {
        var path = Project();
        Staged(path, Sense(path).Id, Edit(Alternative(Sense(path), "en"), [new TextRun("café", "en")]));
        Applied(path);
        var stored = Alternative(Sense(path), "en");

        var composed = stored.Runs.Select(Carried).Select(run => run with { Text = run.Text.Normalize(System.Text.NormalizationForm.FormC) }).ToArray();
        var staged = Staged(path, Sense(path).Id, Edit(stored, composed));

        Assert.Equal(0, staged.OperationCount);
        Assert.Equal(0, PendingOperations(path));
    }

    [Fact]
    public void AWritingSystemTagIsStagedAsTheProjectSpellsItSoACasedTagReplacesTheSameEdit()
    {
        var path = Project();
        var sense = Sense(path);
        var english = Alternative(sense, "en");
        Staged(path, sense.Id, new TextRichStringPayload(Definition, "EN", [new TextRun("first", "EN")], new(english.Text, english.Digest)));

        Staged(path, sense.Id, Edit(english, [new TextRun("second", "en")]));

        var operation = Assert.Single(ReadDraft(path).Operations);
        Assert.Equal("en", operation.After["ws"].GetString());
        Assert.Equal("second", ProposalCommands.PendingTextRichString(new TextRichStringFieldRequest(path, sense.Id, Definition, "En")).Value!.RichString!.Text);
    }

    [Fact]
    public void AValueTheProjectCouldNotLoadBackIsRefusedWhenStaged()
    {
        var path = Project();
        var sense = Sense(path);
        var unloadable = new TextProps(new Dictionary<int, (int, int)> { [(int)FwTextPropType.ktptBold] = ((int)FwTextPropVar.ktpvEnum, 7) },
            new Dictionary<int, string>());

        var staged = ProposalCommands.StageTextRichString(new StageTextRichStringRequest(path, sense.Id,
            Edit(Alternative(sense, "en"), [new TextRun("x", "en", Props: unloadable)])), TestActors.Person);

        Assert.False(staged.Succeeded);
        Assert.Equal(0, PendingOperations(path));
    }

    [Fact]
    public void AnAlternativeClearedToEmptyIsEditedAgainFromEmptyWithoutDrift()
    {
        var path = Project();
        Staged(path, Sense(path).Id, Edit(Alternative(Sense(path), "en"), []));
        Applied(path);
        var cleared = Alternative(Sense(path), "en");
        Assert.Empty(cleared.Runs);

        Staged(path, Sense(path).Id, Edit(cleared, [new TextRun("again", "en")]));
        Applied(path);

        Assert.Equal("again", Alternative(Sense(path), "en").Text);
    }

    [Fact]
    public void AnEditOfAFieldTheTargetDoesNotHaveIsRefusedWhenStaged()
    {
        var path = Project();
        var entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;

        var staged = ProposalCommands.StageTextRichString(new StageTextRichStringRequest(path, entry,
            new TextRichStringPayload(Definition, "en", [new TextRun("x", "en")], new("", TextRunsDigest.Of([])))), TestActors.Person);

        Assert.False(staged.Succeeded);
        Assert.Contains("has no field", staged.Refusal!.Message, StringComparison.Ordinal);
    }

    private static readonly TextProps Bold = new(new Dictionary<int, (int, int)> { [(int)FwTextPropType.ktptBold] = ((int)FwTextPropVar.ktpvEnum, 1) }, new Dictionary<int, string>());

    private static TextRichStringPayload Edit(RichStringAlternative began, IReadOnlyList<TextRun> runs) =>
        new(Definition, began.WritingSystem, runs, new(began.Text, began.Digest));

    private static DraftOperation Generated(string target, string ws) => new()
    {
        OperationId = CanonicalId.Mint().Value,
        Kind = "lexical/lexSense/setDefinition",
        Target = target,
        After = new Dictionary<string, JsonElement>
        {
            ["ws"] = JsonSerializer.SerializeToElement(ws),
            ["text"] = JsonSerializer.SerializeToElement("y"),
        },
    };

    private static DraftDocument ReadDraft(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return ProposalCommands.DeserializeDraft(new ProposalRepository(database).FindPendingChangesDraft()!.ProposalJson!);
    }

    // The Draft is written straight, as an agent's or another screen's edits would already be there.
    private static void EditDraft(string path, Action<DraftDocument> change)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var pending = repository.FindPendingChangesDraft()!;
        var draft = ProposalCommands.DeserializeDraft(pending.ProposalJson!);
        change(draft);
        draft.ContractVersions["lexical"] = "1.0";
        Assert.True(repository.TrySaveDraft(pending.DraftName!, pending.ProposalJson!, ProposalCommands.SerializeDraft(draft)));
    }

    private static string[] ProvenanceOperationIds(string path) => ReadDraft(path).ComposerProvenance
        .SelectMany(entry => entry.GetProperty("operationIds").EnumerateArray().Select(id => id.GetString()!)).ToArray();

    private static TextRun Carried(GdrRun run) => new(run.Text, run.WritingSystem, run.Style, new(
        run.Properties.Ints.ToDictionary(pair => pair.Key, pair => (pair.Value.Variation, pair.Value.Value)),
        run.Properties.Strings.Where(pair => pair.Key is not (133 or 6)).ToDictionary(pair => pair.Key, pair => pair.Value)), run.ObjData);

    private static OperationEnvelope Operation(string kind, CanonicalId target, JsonElement after) =>
        new(CanonicalId.Mint(), kind, target: target, after: after);

    private SenseDefinitions Sense(string path)
    {
        var read = RichStringQuery.SenseDefinitions(path);
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return read.Value!.Senses.Single(sense => sense.Id == CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value);
    }

    private static RichStringAlternative Alternative(SenseDefinitions sense, string ws) => sense.Definition.Single(item => item.WritingSystem == ws);

    private void InFieldWorks(string path, Action<LcmCache, ILexSense> change)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => change(cache, sense));
        new FwDataProjectLoader().SavePrivate(cache);
    }

    // The first sense's English Definition is "x" then "y" in Emphasis; its Arabic one is empty.
    private string Project() => shared.RestoreProject(pristine);

    private static ComposedOperationsResponse Staged(string path, string target, TextRichStringPayload richString)
    {
        var staged = ProposalCommands.StageTextRichString(new StageTextRichStringRequest(path, target, richString), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        return staged.Value!;
    }

    // After a FieldWorks edit Apply first asks for a refresh, then checks the field.
    private static CommandOutcome<ApplyPendingResult> AppliedAfterRefresh(string path)
    {
        Assert.Equal(RefusalCodes.ChangeRefreshRequired, Apply(path).Refusal?.Code);
        Recaptured(path);
        return Apply(path);
    }

    private static void Recaptured(string path) =>
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

    private static CommandOutcome<ApplyPendingResult> Apply(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            return PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Applied(string path)
    {
        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied, applied.Value.Summary);
        Recaptured(path);
    }

    private static int PendingOperations(string path) => ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
        (database, _) => CommandOutcome<string>.Success(new ProposalRepository(database).FindPendingChangesDraft()!.ProposalJson!))
        .Value! is { } json ? JsonDocument.Parse(json).RootElement.GetProperty("operations").GetArrayLength() : 0;

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "rich-string-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
