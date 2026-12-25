using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Generator;
using SIL.Motif.Generator.Manifest;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.RichText;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.TextEditing;
using SIL.Motif.Host.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A person's paragraph edit of a rich-text field, staged in the pending-changes Draft and applied to a project
/// built at run time from <see cref="SeededGdrs"/> (ADR 0002), then read back through <c>guide show</c>.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TextParagraphsApplyTests(
    PristineProjectFixture pristine,
    TextParagraphsApplyTests.ProjectTemplate template)
    : IClassFixture<TextParagraphsApplyTests.ProjectTemplate>
{
    private const string Discussion = "CmPossibility.Discussion";

    /// <summary>Shares immutable seeded Guide snapshots restored per test at stable working paths.</summary>
    public sealed class ProjectTemplate : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string? _root;
        private string? _baseWork;
        private string? _baseSnapshot;
        private string? _baseFwDataPath;
        private string? _driftSnapshot;
        private Dictionary<string, GdrShowResponse>? _baseShows;
        private string? _baseGdr2Id;

        public ProjectTemplate(PristineProjectFixture pristine)
        {
            try
            {
                _pristine = pristine;
                _root = MachineScope.UniqueScratch("motif-text-paragraphs-template-");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string RestoreBase()
        {
            EnsureBase();
            RestoreDirectory(_baseSnapshot!, _baseWork!);
            return _baseFwDataPath!;
        }

        internal string RestoreDriftStaged()
        {
            EnsureBase();
            if (_driftSnapshot is null)
            {
                _driftSnapshot = Path.Combine(_root!, "drift-snapshot");
                try
                {
                    RestoreDirectory(_baseSnapshot!, _baseWork!);
                    var record = _baseShows!["GDR-1"];
                    var second = record.Discussion[1];
                    Staged(_baseFwDataPath!, record.Record.Id, Edit([record.Discussion[0].Key, second.Key],
                        [new TextParagraphChange(1, second.Key, "Normal",
                            [new TextRun("changed", second.Runs[0].WritingSystem)])], [], second));
                    SnapshotDirectoryAtomic(_baseWork!, _baseFwDataPath!, _driftSnapshot);
                }
                catch
                {
                    TryDeleteDirectory(_driftSnapshot);
                    _driftSnapshot = null;
                    throw;
                }
            }
            else
            {
                RestoreDirectory(_driftSnapshot, _baseWork!);
            }
            return _baseFwDataPath!;
        }

        internal GdrShowResponse BaseShow(string id)
        {
            EnsureBase();
            return _baseShows![id];
        }

        internal string BaseGdr2Id()
        {
            EnsureBase();
            return _baseGdr2Id!;
        }

        private void EnsureBase()
        {
            if (_baseSnapshot is not null) return;
            _baseWork = Path.Combine(_root!, "base-work");
            _baseSnapshot = Path.Combine(_root!, "base-snapshot");
            try
            {
                string sourceDir;
                string fwDataName;
                using (var cache = _pristine.NewScratch())
                {
                    SeededGdrs.Seed(cache);
                    new FwDataProjectLoader().SavePrivate(cache);
                    sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                    fwDataName = Path.GetFileName(cache.ProjectId.Path);
                }
                // Cache is disposed above so no .fwdata.lock is held while copying.
                QuiesceDatabasesUnder(_baseWork);
                if (Directory.Exists(_baseWork))
                    Directory.Delete(_baseWork, recursive: true);
                PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, _baseWork);
                _baseFwDataPath = Path.Combine(_baseWork, fwDataName);
                Assert.True(BaselineCaptureCommand.Capture(
                    new BaselineCaptureRequest(_baseFwDataPath), RootFor(_baseFwDataPath)).Succeeded);
                _baseShows = new Dictionary<string, GdrShowResponse>(StringComparer.Ordinal)
                {
                    ["GDR-1"] = Show(_baseFwDataPath, "GDR-1"),
                    ["GDR-1a"] = Show(_baseFwDataPath, "GDR-1a"),
                    ["GDR-2"] = Show(_baseFwDataPath, "GDR-2"),
                };
                _baseGdr2Id = GdrQuery.ListWhole(new GdrListRequest(_baseFwDataPath)).Value!.Records
                    .Single(record => record.Abbreviation == "GDR-2").Id;
                SnapshotDirectoryAtomic(_baseWork, _baseFwDataPath, _baseSnapshot);
            }
            catch
            {
                TryDeleteDirectory(_baseWork);
                TryDeleteDirectory(_baseSnapshot);
                _baseWork = null;
                _baseSnapshot = null;
                _baseFwDataPath = null;
                _baseShows = null;
                _baseGdr2Id = null;
                throw;
            }
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = SourceApprovalTestBase.StorePathFor(fwDataPath);
            CheckpointDatabasesUnder(sourceDir, storePath);
            var stagingDir = targetDir + ".staging";
            QuiesceDatabasesUnder(stagingDir);
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                QuiesceDatabasesUnder(targetDir);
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
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = SourceApprovalTestBase.StorePathFor(workFwDataPath);
            var workDatabases = CollectDatabasesUnder(workDir, workStorePath);
            QuiesceDatabasesUnder(workDir);
            TryQuiesceStore(workStorePath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var db in workDatabases)
                TryDeleteOrphanSidecars(db);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var name = Path.GetFileName(file);
                if (name.Equals("motif.db-wal", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("motif.db-shm", StringComparison.OrdinalIgnoreCase)) continue;
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }

        private static HashSet<string> CollectDatabasesUnder(string root, string? extraStorePath = null)
        {
            var dbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (extraStorePath is not null) dbs.Add(extraStorePath);
            if (!Directory.Exists(root)) return dbs;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var db in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                    dbs.Add(db);
            return dbs;
        }

        private static void CheckpointDatabasesUnder(string root, string? extraStorePath = null)
        {
            foreach (var db in CollectDatabasesUnder(root, extraStorePath))
            {
                if (!File.Exists(db)) continue;
                if (Path.GetFileName(db).Equals("motif.db", StringComparison.OrdinalIgnoreCase))
                {
                    CheckpointMachineDatabase(db);
                }
                else
                {
                    StoreFiles.Quiesce(db);
                    MotifDatabase.CheckpointHeldExclusively(db);
                }
            }
        }

        private static void CheckpointMachineDatabase(string dbPath)
        {
            StoreFiles.Quiesce(dbPath);
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 30,
            }.ToString();
            using (var connection = new SqliteConnection(cs))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = command.ExecuteReader();
                // Columns: busy, log frames, checkpointed frames; the last two are -1 outside WAL mode.
                if (reader.Read() && (reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0))
                    throw new IOException($"The machine store's write-ahead log could not be fully checkpointed: {dbPath}");
            }
            StoreFiles.Quiesce(dbPath);
        }

        private static void TryQuiesceStore(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDeleteOrphanSidecars(string storePath)
        {
            try { StoreFiles.DeleteOrphanSidecars(storePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void QuiesceDatabasesUnder(string root)
        {
            if (!Directory.Exists(root)) return;
            try
            {
                foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                    foreach (var db in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                        TryQuiesceStore(db);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDeleteDirectory(string? path)
        {
            if (path is null) return;
            QuiesceDatabasesUnder(path);
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            TryDeleteDirectory(_root);
        }
    }

    [Fact]
    public async Task AStagedGdrEditRefusesCoreWorkflowAndCliApply()
    {
        var path = ProjectWithGdrs();
        var proposalId = ApplyReconciliationTests.CreateMeasuredProposal(path, "other-gdr-target",
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, SeededProject.FirstGloss + " GDR test");
        var shown = template.BaseShow("GDR-1");
        var runs = shown.Discussion[0].Runs.Select(Carried).ToArray();
        runs[0] = runs[0] with { Text = "edited" };
        StagedFirst(path, shown, runs);
        var core = ProposalCommands.Apply(new ApplyRequest(path, "1.0", proposalId, TestActors.Person, Force: true));
        var workflow = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, proposalId, null, TestActors.Person));
        var cli = await CliInProcess.RunAsync(CliProcess.Start(IsolatedRunner.Options(RootFor(path)),
            "apply", "--proposal", proposalId, "--project", path, "--json"));
        var refusal = Assert.IsType<Refusal>(core.Refusal);
        Assert.Equal(RefusalCodes.ApplyPendingChanges, refusal.Code);
        Assert.Equal(refusal.Code, workflow.Refusal?.Code);
        Assert.Contains("Guide section 'title-1'", refusal.Message);
        Assert.True(cli.ExitCode != 0, cli.Error);
        var failure = ProjectionJson.Deserialize<FailureEnvelope>(cli.Error)!;
        Assert.Equal(refusal.Code, failure.Code);
        Assert.Contains("Guide section 'title-1'", failure.Message);
    }

    [Fact]
    public void AnEditedParagraphKeepsItsStyledRunLinkAndObjectAndAnUntouchedOneIsAsItWas()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var (first, second) = (shown.Discussion[0], shown.Discussion[1]);
        var typed = first.Runs.Select(Carried).ToArray();
        typed[0] = typed[0] with { Text = "x more" };

        Staged(path, shown.Record.Id, Edit([first.Key, second.Key],
            [new TextParagraphChange(0, first.Key, "Normal", typed, Props(first.Properties))], [], first));
        Applied(path);

        var after = Show(path, "GDR-1");
        Assert.Equal([first.Key, second.Key], after.Discussion.Select(paragraph => paragraph.Key));
        Assert.Equal("x more" + Text(first)[1..], Text(after.Discussion[0]));
        Assert.Equal(Runs(first).Skip(1), Runs(after.Discussion[0]).Skip(1));
        Assert.Equal("Emphasis", after.Discussion[0].Runs.Single(run => run.Text == "y").Style);
        Assert.Equal(SeededGdrs.HyperlinkData, after.Discussion[0].Runs.Single(run => run.Text == "link").ObjData);
        Assert.Equal(SeededGdrs.ObjectData, after.Discussion[0].Runs.Single(run => run.Text == "￼").ObjData);
        Assert.Equal(TextRunsDigest.Of(second), TextRunsDigest.Of(after.Discussion[1]));
        Assert.True(after.Discussion[1].RightToLeft);
    }

    [Fact]
    public void BoldItalicAndUnderlineWithNoTextChangeAreAppliedAndReadBack()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var first = shown.Discussion[0];
        var runs = first.Runs.Select(Carried).ToArray();
        runs[0] = runs[0] with
        {
            Props = Toggle(Toggle(Toggle(runs[0].Props, TextPropertyNumbers.Bold, 1), TextPropertyNumbers.Italic, 1),
                TextPropertyNumbers.Underline, TextPropertyNumbers.UnderlineSingle),
        };

        StagedFirst(path, shown, runs);
        Applied(path);

        var after = Show(path, "GDR-1").Discussion[0];
        Assert.Equal(Text(first), Text(after));
        var ints = after.Runs[0].Properties.Ints;
        Assert.Equal(new GdrIntProperty(TextPropertyNumbers.VariationEnum, 1), ints[TextPropertyNumbers.Bold]);
        Assert.Equal(new GdrIntProperty(TextPropertyNumbers.VariationEnum, 1), ints[TextPropertyNumbers.Italic]);
        Assert.Equal(new GdrIntProperty(TextPropertyNumbers.VariationEnum, TextPropertyNumbers.UnderlineSingle), ints[TextPropertyNumbers.Underline]);
        Assert.False(after.Runs[1].Properties.Ints.ContainsKey(TextPropertyNumbers.Bold));
    }

    [Fact]
    public void ACharacterStyleIsAppliedAndAnotherRemovedAndBothReadBack()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var runs = shown.Discussion[0].Runs.Select(Carried).ToArray();
        runs[0] = runs[0] with { CharacterStyle = SeededGdrs.StrongStyle };
        runs[1] = runs[1] with { CharacterStyle = null };

        StagedFirst(path, shown, runs);
        Applied(path);

        var after = Show(path, "GDR-1").Discussion[0];
        Assert.Equal(("x", SeededGdrs.StrongStyle), (after.Runs[0].Text, after.Runs[0].Style));
        Assert.Equal(("y", null), (after.Runs[1].Text, after.Runs[1].Style));
        Assert.DoesNotContain(after.Runs, run => run.Style == "Emphasis");
    }

    [Fact]
    public void AParagraphStyleChangeIsAppliedAndReadsBack()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var first = shown.Discussion[0];

        Staged(path, shown.Record.Id, Edit([first.Key, shown.Discussion[1].Key],
            [new TextParagraphChange(0, first.Key, SeededGdrs.QuoteStyle, first.Runs.Select(Carried).ToArray(), Props(first.Properties))],
            [], first));
        Applied(path);

        var after = Show(path, "GDR-1");
        Assert.Equal(SeededGdrs.QuoteStyle, after.Discussion[0].Style);
        Assert.Equal(Runs(first), Runs(after.Discussion[0]));
        Assert.Equal("Normal", after.Discussion[1].Style);
    }

    [Fact]
    public void AWritingSystemChangeAndTypingOnInARightToLeftOneAreAppliedAndReadBack()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var runs = shown.Discussion[0].Runs.Select(Carried).ToList();
        runs[0] = runs[0] with { Ws = SeededProject.RightToLeftTag };
        runs.Add(new TextRun("ب", SeededProject.RightToLeftTag));

        StagedFirst(path, shown, runs);
        Applied(path);

        var after = Show(path, "GDR-1").Discussion[0];
        Assert.False(after.RightToLeft);
        Assert.Equal(("x", SeededProject.RightToLeftTag), (after.Runs[0].Text, after.Runs[0].WritingSystem));
        Assert.Equal(("ب", SeededProject.RightToLeftTag), (after.Runs[^1].Text, after.Runs[^1].WritingSystem));
        Assert.Equal(shown.DefaultAnalysis, after.Runs[1].WritingSystem);
    }

    [Fact]
    public void ALinkToAnotherRecordIsAppliedAndReadsBackResolvedBesideTheExistingLinkAndObject()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var targetId = template.BaseGdr2Id();
        var runs = shown.Discussion[0].Runs.Select(Carried).ToList();
        var linkData = GdrReader.LinkData(Path.GetFileNameWithoutExtension(path), targetId);
        runs.Insert(1, new TextRun("GDR-2", shown.DefaultAnalysis, SeededGdrs.HyperlinkStyle, ObjData: linkData));

        StagedFirst(path, shown, runs);
        Applied(path);

        var after = Show(path, "GDR-1").Discussion[0];
        var link = after.Runs.Single(run => run.Text == "GDR-2");
        Assert.Equal(linkData, link.ObjData);
        Assert.Equal(SeededGdrs.HyperlinkStyle, link.Style);
        Assert.Equal(GdrReader.ListTool, FieldWorksLinks.ToolOf(link.ObjData![1..]));
        Assert.Equal(new GdrLinkTarget(GdrLinkState.Resolved, "List item", "title-2", "abstract-2"), link.Target);
        Assert.Equal(SeededGdrs.HyperlinkData, after.Runs.Single(run => run.Text == "link").ObjData);
        Assert.Equal(SeededGdrs.ObjectData, after.Runs.Single(run => run.Text == "￼").ObjData);
    }

    [Fact]
    public void AFieldWorksFormattingChangeHoldsAFormattingOnlyEdit()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var runs = shown.Discussion[0].Runs.Select(Carried).ToArray();
        runs[0] = runs[0] with { CharacterStyle = SeededGdrs.StrongStyle };
        StagedFirst(path, shown, runs);
        InFieldWorks(path, "GDR-1", (cache, text) =>
        {
            var paragraph = (IStTxtPara)text.ParagraphsOS[0];
            var italic = paragraph.Contents.GetBldr();
            italic.SetIntPropValues(0, 1, (int)FwTextPropType.ktptItalic, (int)FwTextPropVar.ktpvEnum, 1);
            paragraph.Contents = italic.GetString();
        });

        var refused = AppliedAfterRefresh(path);

        Assert.Equal(RefusalCodes.TextFieldStale, refused.Refusal?.Code);
        Assert.Null(Show(path, "GDR-1").Discussion[0].Runs[0].Style);
    }

    private static void StagedFirst(string path, GdrShowResponse shown, IReadOnlyList<TextRun> runs)
    {
        var first = shown.Discussion[0];
        Staged(path, shown.Record.Id, Edit([first.Key, shown.Discussion[1].Key],
            [new TextParagraphChange(0, first.Key, "Normal", runs, Props(first.Properties))], [], first));
    }

    [Fact]
    public void AnEditedRightToLeftParagraphStaysRightToLeftAndItsTextIsWrittenDecomposed()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");
        var second = shown.Discussion[1];

        Staged(path, shown.Record.Id, Edit([shown.Discussion[0].Key, second.Key],
            [new TextParagraphChange(1, second.Key, "Normal", [Carried(second.Runs[0]) with { Text = "café" }],
                Props(second.Properties))], [], second));
        Applied(path);

        var after = Show(path, "GDR-1").Discussion[1];
        Assert.True(after.RightToLeft);
        Assert.Equal("café", Text(after));
    }

    [Fact]
    public void ANewParagraphGetsAKeyAndAJoinRemovesIt()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1a");
        var only = Assert.Single(shown.Discussion);
        var ws = only.Runs[0].WritingSystem;

        Staged(path, shown.Record.Id, Edit([only.Key, null],
            [new TextParagraphChange(1, null, "Normal", [new TextRun("w", ws)])], []));
        Applied(path);
        var split = Show(path, "GDR-1a");
        Assert.Equal(["z", "w"], split.Discussion.Select(Text));
        Assert.Equal(only.Key, split.Discussion[0].Key);
        Assert.NotNull(split.Discussion[1].Key);

        Staged(path, shown.Record.Id, Edit([only.Key],
            [new TextParagraphChange(0, only.Key, "Normal", [new TextRun("zw", ws)])],
            [split.Discussion[1].Key!], split.Discussion[0], split.Discussion[1]));
        Applied(path);

        var joined = Assert.Single(Show(path, "GDR-1a").Discussion);
        Assert.Equal((only.Key, "zw"), (joined.Key, Text(joined)));
    }

    [Fact]
    public void AFieldWithNoTextYetGetsOne()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-2");
        Assert.Empty(shown.Discussion);

        Staged(path, shown.Record.Id, Edit([null],
            [new TextParagraphChange(0, null, "Normal", [new TextRun("first", shown.DefaultAnalysis)])], []));
        Applied(path);

        Assert.Equal("first", Text(Assert.Single(Show(path, "GDR-2").Discussion)));
    }

    [Fact]
    public void ATableInTheProjectsTableStylesIsWrittenAndReadsBackAsOneThroughGdrShow()
    {
        var path = ProjectWithGdrs(SeededGdrs.SeedTableStyles);
        var shown = Show(path, "GDR-2");
        Assert.Contains(shown.Styles, style => style is { Name: MotifMarkdownStyles.TableHeader, Kind: GdrStyleKind.Paragraph });
        Assert.Contains(shown.Styles, style => style is { Name: MotifMarkdownStyles.TableRow, Kind: GdrStyleKind.Paragraph });

        Staged(path, shown.Record.Id, Edit([null, null, null], TableRows(shown.DefaultAnalysis), []));
        Applied(path);

        var after = Show(path, "GDR-2");
        Assert.Equal([MotifMarkdownStyles.TableHeader, MotifMarkdownStyles.TableRow, MotifMarkdownStyles.TableRow],
            after.Discussion.Select(paragraph => paragraph.Style));
        Assert.Equal(["Form\tGloss", "form-1\tgloss-1", "form-2\tgloss-2"], after.Discussion.Select(Text));
        Assert.Contains(after.Styles, style => style.Name == MotifMarkdownStyles.TableRow);
    }

    [Fact]
    public void AStyleTheFieldAlreadyUsesStillStagesThoughTheProjectLacksIt()
    {
        var path = ProjectWithGdrs();
        InFieldWorks(path, "GDR-1a", (_, text) => ((IStTxtPara)text.ParagraphsOS[0]).StyleName = "Legacy Style");
        Recaptured(path);
        var shown = Show(path, "GDR-1a");
        var only = Assert.Single(shown.Discussion);
        Assert.Equal("Legacy Style", only.Style);

        Staged(path, shown.Record.Id, Edit([only.Key],
            [new TextParagraphChange(0, only.Key, "Legacy Style", [new TextRun("edited", only.Runs[0].WritingSystem)])], [], only));

        Assert.Equal(1, PendingOperations(path));
    }

    [Fact]
    public void AParagraphStyleTheProjectLacksIsRefusedAtStagingNamingTheStyle()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-2");

        var refused = ProposalCommands.StageTextParagraphs(new StageTextParagraphsRequest(path, shown.Record.Id,
            Edit([null, null, null], TableRows(shown.DefaultAnalysis), [])), TestActors.Person);

        Assert.Equal(RefusalCodes.TextStyleUnknown, refused.Refusal?.Code);
        Assert.Equal(MotifMarkdownStyles.TableHeader, refused.Refusal!.Facts["style"]);
        Assert.Equal("paragraph", refused.Refusal.Facts["styleKind"]);
        Assert.Contains($"'{MotifMarkdownStyles.TableHeader}'", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, PendingOperations(path));
    }

    [Fact]
    public void ACharacterStyleTheProjectLacksIsRefusedAtStaging()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-2");

        var refused = ProposalCommands.StageTextParagraphs(new StageTextParagraphsRequest(path, shown.Record.Id,
            Edit([null], [new TextParagraphChange(0, null, "Normal", [new TextRun("x", shown.DefaultAnalysis, "No Such Style")])], [])), TestActors.Person);

        Assert.Equal(RefusalCodes.TextStyleUnknown, refused.Refusal?.Code);
        Assert.Equal(("No Such Style", "character"), (refused.Refusal!.Facts["style"], refused.Refusal.Facts["styleKind"]));
    }

    private static TextParagraphChange[] TableRows(string ws) =>
    [
        new(0, null, MotifMarkdownStyles.TableHeader, [new TextRun("Form\tGloss", ws)]),
        new(1, null, MotifMarkdownStyles.TableRow, [new TextRun("form-1\tgloss-1", ws)]),
        new(2, null, MotifMarkdownStyles.TableRow, [new TextRun("form-2\tgloss-2", ws)]),
    ];

    [Fact]
    public void ALaterSessionReplacesTheFieldsEditAndAnEditBackToTheStartLeavesTheDraft()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1a");
        var only = shown.Discussion[0];

        Staged(path, shown.Record.Id, Typed(only, "za"));
        var second = Staged(path, shown.Record.Id, Typed(only, "zab"));

        Assert.Equal(1, second.OperationCount);
        Assert.Equal(TextParagraphsOperationKinds.Set, Assert.Single(second.Operations).Kind);
        Assert.Equal(0, Staged(path, shown.Record.Id, Edit([only.Key], [], [])).OperationCount);
    }

    [Fact]
    public void AFieldWorksEditAfterStagingRefusesThatFieldAndKeepsEveryEditInTheDraftUntilItIsEditedAgain()
    {
        var path = ProjectWithGdrs();
        var nested = template.BaseShow("GDR-1a");
        var record = template.BaseShow("GDR-1");
        var second = record.Discussion[1];
        Staged(path, record.Record.Id, Edit([record.Discussion[0].Key, second.Key],
            [new TextParagraphChange(1, second.Key, "Normal", [new TextRun("changed", second.Runs[0].WritingSystem)])], [], second));
        Staged(path, nested.Record.Id, Typed(nested.Discussion[0], "zz"));
        InFieldWorks(path, "GDR-1a", (cache, text) =>
            ((IStTxtPara)text.ParagraphsOS[0]).Contents = TsStringUtils.MakeString("fw", cache.DefaultAnalWs));

        var refused = AppliedAfterRefresh(path);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.TextFieldStale, refused.Refusal!.Code);
        Assert.Equal(nested.Record.Id, refused.Refusal.Facts!["owner"]);
        Assert.Equal(Discussion, refused.Refusal.Facts["field"]);
        Assert.Equal(2, PendingOperations(path));
        Assert.Equal("ar-text", Text(Show(path, "GDR-1").Discussion[1]));

        Staged(path, nested.Record.Id, Typed(Show(path, "GDR-1a").Discussion[0], "fw zz"));
        Applied(path);

        Assert.Equal("changed", Text(Show(path, "GDR-1").Discussion[1]));
        Assert.Equal("fw zz", Text(Assert.Single(Show(path, "GDR-1a").Discussion)));
    }

    public static TheoryData<string> FieldWorksChanges => ["format", "style", "character style", "writing system", "add", "remove", "move"];

    [Theory]
    [MemberData(nameof(FieldWorksChanges))]
    public void AFieldWorksChangeToTheFieldAfterStagingIsDrift(string change)
    {
        var path = template.RestoreDriftStaged();
        InFieldWorks(path, "GDR-1", (cache, text) =>
        {
            var paragraphs = text.ParagraphsOS.Cast<IStTxtPara>().ToArray();
            switch (change)
            {
                case "format":
                    var bold = paragraphs[1].Contents.GetBldr();
                    bold.SetIntPropValues(0, 2, (int)FwTextPropType.ktptBold, (int)FwTextPropVar.ktpvEnum, 1);
                    paragraphs[1].Contents = bold.GetString();
                    break;
                case "style":
                    paragraphs[1].StyleName = "Emphasis";
                    break;
                case "character style":
                    var styled = paragraphs[1].Contents.GetBldr();
                    styled.SetStrPropValue(0, 2, (int)FwTextPropType.ktptNamedStyle, SeededGdrs.StrongStyle);
                    paragraphs[1].Contents = styled.GetString();
                    break;
                case "writing system":
                    var moved = paragraphs[1].Contents.GetBldr();
                    moved.SetIntPropValues(0, 2, (int)FwTextPropType.ktptWs, 0, cache.DefaultAnalWs);
                    paragraphs[1].Contents = moved.GetString();
                    break;
                case "add":
                    var added = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                    text.ParagraphsOS.Add(added);
                    added.Contents = TsStringUtils.MakeString("new", cache.DefaultAnalWs);
                    break;
                case "remove":
                    text.ParagraphsOS.Remove(paragraphs[0]);
                    break;
                case "move":
                    text.ParagraphsOS.MoveTo(1, 1, text.ParagraphsOS, 0);
                    break;
            }
        });

        var refused = AppliedAfterRefresh(path);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.TextFieldStale, refused.Refusal!.Code);
    }

    [Fact]
    public void AKeyFromAnotherTextIsRefused()
    {
        var path = ProjectWithGdrs();
        var record = template.BaseShow("GDR-1");
        var foreign = template.BaseShow("GDR-1a").Discussion[0];
        Staged(path, record.Record.Id, Edit([record.Discussion[0].Key, record.Discussion[1].Key, foreign.Key],
            [new TextParagraphChange(2, foreign.Key, "Normal", [new TextRun("moved", foreign.Runs[0].WritingSystem)])], [], foreign));

        var refused = Apply(path);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.TextFieldStale, refused.Refusal!.Code);
        Assert.Equal("z", Text(Assert.Single(Show(path, "GDR-1a").Discussion)));
    }

    [Fact]
    public void AnEmptyNewParagraphIsWrittenAndReadsBackInTheFieldsDefaultWritingSystem()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1");

        Staged(path, shown.Record.Id, Edit([shown.Discussion[0].Key, shown.Discussion[1].Key, null],
            [new TextParagraphChange(2, null, "Normal", [])], []));
        Applied(path);

        // FieldWorks saves no Contents for an empty paragraph, so it reads back in the field's default.
        var added = Show(path, "GDR-1").Discussion[2];
        Assert.Equal("", Text(added));
        Assert.Equal(shown.DefaultAnalysis, added.DefaultWritingSystem);
    }

    [Fact]
    public void ADraftThatCannotBeReadIsRefusedNotTakenForOneWithoutAnEdit()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1a");
        var only = shown.Discussion[0];
        Staged(path, shown.Record.Id, Edit([only.Key], [new TextParagraphChange(0, only.Key, "Normal", [new TextRun("w", only.Runs[0].WritingSystem)])], [], only));
        Assert.True(ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new ProposalRepository(database);
            var draft = repository.FindPendingChangesDraft()!;
            return CommandOutcome<string>.Success(repository.TrySaveDraft(draft.DraftName!, draft.ProposalJson!, "[]") ? "saved" : null);
        }).Value is "saved");

        var pending = ProposalCommands.PendingTextParagraphs(new TextParagraphsFieldRequest(path, shown.Record.Id, Discussion));

        Assert.False(pending.Succeeded);
        Assert.Equal("draft.invalid", pending.Refusal!.Code);
    }

    [Fact]
    public void DiscardingTakesTheFieldsEditOutOfTheDraftEvenWhenItAddedAParagraph()
    {
        var path = ProjectWithGdrs();
        var shown = template.BaseShow("GDR-1a");
        var only = shown.Discussion[0];
        var request = new TextParagraphsFieldRequest(path, shown.Record.Id, Discussion);
        Staged(path, shown.Record.Id, Edit([only.Key, null],
            [new TextParagraphChange(1, null, "Normal", [new TextRun("w", only.Runs[0].WritingSystem)])], []));
        InFieldWorks(path, "GDR-1a", (cache, text) =>
            ((IStTxtPara)text.ParagraphsOS[0]).Contents = TsStringUtils.MakeString("fw", cache.DefaultAnalWs));

        var pending = ProposalCommands.PendingTextParagraphs(request);
        Assert.True(pending.Succeeded, pending.Refusal?.Message);
        Assert.Equal([only.Key, null], Assert.IsType<TextParagraphsPayload>(pending.Value!.Paragraphs).Order);
        Assert.True(ProposalCommands.DiscardTextParagraphs(request, TestActors.Person).Succeeded);

        Assert.Equal(0, PendingOperations(path));
        Assert.Null(ProposalCommands.PendingTextParagraphs(request).Value!.Paragraphs);
    }

    [Fact]
    public void TheEditableFieldsAreTheInventorysStTextFieldsAndTheNotebookSectionsLessATextsContents()
    {
        var inventory = ManifestTsvParser.Parse(RepoPaths.DefaultManifestPath())
            .Where(row => row.Scope == "in" && row.Kind == "owning" && row.Sig == "StText" && row.Card == "atomic")
            .Select(row => $"{row.Class}.{row.Field}").ToArray();

        Assert.Contains("Text.Contents", inventory);
        string[] notebookSections = ["Conclusions", "Discussion", "ExternalMaterials", "FurtherQuestions", "Hypothesis",
            "PersonalNotes", "ResearchPlan"];
        Assert.Equal(inventory.Where(field => field != "Text.Contents")
            .Concat(notebookSections.Select(section => "RnGenericRec." + section)).Order(), TextParagraphFields.Names.Order());
    }

    [Theory]
    [InlineData("{\"field\":\"Text.Contents\",\"order\":[],\"changed\":[],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[\"KEY\"],\"changed\":[{\"index\":0,\"key\":\"KEY\",\"runs\":[]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[\"KEY\"],\"changed\":[],\"removed\":[\"KEY\"],\"expected\":{\"KEY\":{\"text\":\"x\",\"style\":\"\",\"runs\":\"\"}}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[\"KEY\"],\"changed\":[{\"index\":0,\"key\":\"KEY\",\"runs\":[{\"text\":\"x\",\"ws\":\"en\"}]}],\"removed\":[],\"expected\":{\"KEY\":\"x\"}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[],\"changed\":[],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[],\"removed\":[],\"expected\":{},\"extra\":1}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"ints\":{\"1\":[0,1]}}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"strings\":{\"133\":\"Emphasis\"}}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"ints\":{\"50\":[0,1]}}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"\uFFFC\",\"ws\":\"en\"}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"ints\":{\"128\":[0,-1]},\"runs\":[{\"text\":\"x\",\"ws\":\"en\"}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"ints\":{\"2\":[0,7]}}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"ints\":{\"17\":[0,9]}}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"ints\":{\"500\":[0,1]}}]}],\"removed\":[],\"expected\":{}}")]
    [InlineData("{\"field\":\"CmPossibility.Discussion\",\"order\":[null],\"changed\":[{\"index\":0,\"runs\":[{\"text\":\"x\",\"ws\":\"en\",\"strings\":{\"500\":\"x\"}}]}],\"removed\":[],\"expected\":{}}")]
    public void AMalformedPayloadIsRefused(string payload)
    {
        using var document = System.Text.Json.JsonDocument.Parse(payload.Replace("KEY", CanonicalId.Mint().Value));

        Assert.ThrowsAny<SIL.Motif.Contract.Parsing.ContractParseException>(() => TextParagraphsPayload.Parse(document.RootElement));
    }

    [Fact]
    public void ObjectDataLiblcmCannotLoadBackIsRefused()
    {
        var objData = (char)FwObjDataTypes.kodtNameGuidHot + "ab";
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            field = Discussion,
            order = new string?[] { null },
            changed = new[] { new { index = 0, runs = new[] { new { text = "x", ws = "en", objData } } } },
            removed = Array.Empty<string>(),
            expected = new { },
        });
        using var document = System.Text.Json.JsonDocument.Parse(payload);

        var refused = Assert.ThrowsAny<SIL.Motif.Contract.Parsing.ContractParseException>(() => TextParagraphsPayload.Parse(document.RootElement));
        Assert.Contains("objData", refused.Message, StringComparison.Ordinal);
    }

    // Each changed or removed paragraph's expected state is what `gdr show` returned for it.
    private static TextParagraphsPayload Edit(IReadOnlyList<string?> order, IReadOnlyList<TextParagraphChange> changed,
        IReadOnlyList<string> removed, params GdrParagraph[] began) => new(Discussion, order, changed, removed,
        began.ToDictionary(paragraph => paragraph.Key!, paragraph => new TextParagraphExpected(Text(paragraph), paragraph.Style ?? "",
            TextRunsDigest.Of(paragraph))));

    private static TextParagraphsPayload Typed(GdrParagraph paragraph, string text) => Edit([paragraph.Key],
        [new TextParagraphChange(0, paragraph.Key, "Normal", [new TextRun(text, paragraph.Runs[0].WritingSystem)])], [], paragraph);

    private static TextRun Carried(GdrRun run) => new(run.Text, run.WritingSystem, run.Style, Props(run.Properties), run.ObjData);

    private static TextProps Props(GdrTextProperties properties) => new(
        properties.Ints.ToDictionary(pair => pair.Key, pair => (pair.Value.Variation, pair.Value.Value)),
        properties.Strings.Where(pair => pair.Key is not (133 or 6)).ToDictionary(pair => pair.Key, pair => pair.Value));

    // The App sets a toggle with the enum variation, as FieldWorks stores toggles.
    private static TextProps Toggle(TextProps? props, int property, int value)
    {
        var ints = props?.Ints.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
        ints[property] = (TextPropertyNumbers.VariationEnum, value);
        return new TextProps(ints, props?.Strings ?? new Dictionary<int, string>());
    }

    private static void InFieldWorks(string path, string abbreviation, Action<LcmCache, IStText> change)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var record = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(possibility => possibility.Abbreviation.AnalysisDefaultWritingSystem.Text == abbreviation);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => change(cache, record.DiscussionOA));
        new FwDataProjectLoader().SavePrivate(cache);
    }

    // After a FieldWorks edit Apply first asks for a refresh, then checks the field.
    private static CommandOutcome<ApplyPendingResult> AppliedAfterRefresh(string path)
    {
        var first = Apply(path);
        Assert.Equal(RefusalCodes.ChangeRefreshRequired, first.Refusal?.Code);
        Recaptured(path);
        return Apply(path);
    }

    private static void Recaptured(string path) =>
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

    private static string Text(GdrParagraph paragraph) => string.Concat(paragraph.Runs.Select(run => run.Text));

    private static IEnumerable<(string, string, string?, string?)> Runs(GdrParagraph paragraph) =>
        paragraph.Runs.Select(run => (run.Text, run.WritingSystem, run.Style, run.ObjData));

    private static GdrShowResponse Show(string path, string id)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return shown.Value!;
    }

    private static ComposedOperationsResponse Staged(string path, string target, TextParagraphsPayload paragraphs)
    {
        var staged = ProposalCommands.StageTextParagraphs(new StageTextParagraphsRequest(path, target, paragraphs), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        return staged.Value!;
    }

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
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
    }

    private static int PendingOperations(string path) => ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
        (database, _) => CommandOutcome<string>.Success(new ProposalRepository(database).FindPendingChangesDraft()!.ProposalJson!))
        .Value! is { } json ? System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("operations").GetArrayLength() : 0;

    private string ProjectWithGdrs(Action<LcmCache>? alsoSeed = null)
    {
        if (alsoSeed is null)
            return template.RestoreBase();
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        alsoSeed(cache);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        return path;
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "text-paragraphs-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
