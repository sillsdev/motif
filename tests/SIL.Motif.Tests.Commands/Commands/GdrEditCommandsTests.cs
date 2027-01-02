using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Commands.Requests;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.RichText;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Grammar Guide authoring by Markdown: staged in a Draft, previewed with as-of, then applied.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrEditCommandsTests(
    PristineProjectFixture pristine,
    GdrEditCommandsTests.SharedGdrFixture shared)
    : IClassFixture<GdrEditCommandsTests.SharedGdrFixture>
{
    public sealed class SharedGdrFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-gdr-edit-shared-");
        private readonly Dictionary<string, (string WorkDir, string SnapshotDir, string FwDataPath)> _templates = new(StringComparer.Ordinal);
        private (string WorkDir, string SnapshotDir, string FwDataPath, string Wordform)? _wordform;
        private (string WorkDir, string SnapshotDir, string FwDataPath, string Allomorph, string Draft)? _allomorph;

        internal string RestorePlain(PristineProjectFixture pristine) =>
            RestoreTemplate("plain", pristine, alsoSeed: null);

        internal string RestoreHeadings(PristineProjectFixture pristine) =>
            RestoreTemplate("headings", pristine, HeadingStyles);

        internal string RestoreStoredBlock(PristineProjectFixture pristine) =>
            RestoreTemplate("stored-block", pristine, cache => { HeadingStyles(cache); SeedStoredBlock(cache); });

        internal (string ProjectPath, string Wordform) RestoreWordformChange(PristineProjectFixture pristine)
        {
            if (_wordform is null)
            {
                var workDir = Path.Combine(_root, "wordform-work");
                var snapshotDir = Path.Combine(_root, "wordform-snapshot");
                try
                {
                    var wordform = Guid.Empty;
                    var path = BuildProjectInWorkDir(pristine, workDir, cache =>
                    {
                        HeadingStyles(cache);
                        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                            wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                                TsStringUtils.MakeString("proposal-word", cache.DefaultVernWs)).Guid);
                        SeededGdrs.SeedLinkedRecord(cache, "GDR-W", wordform);
                    });
                    var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
                    var wordformId = CanonicalId.FromGuid(wordform).Value;
                    var staged = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText, initial.Value!.Revision,
                        new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", wordformId, "proposal-word")), TestActors.Person);
                    Assert.True(staged.Succeeded, staged.Refusal?.Message);
                    SnapshotDirectoryAtomic(workDir, path, snapshotDir);
                    _wordform = (workDir, snapshotDir, path, wordformId);
                }
                catch
                {
                    TryDeleteDirectory(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            var entry = _wordform.Value;
            return (RestoreDirectory(entry.SnapshotDir, entry.WorkDir), entry.Wordform);
        }

        internal (string ProjectPath, string Allomorph, string Draft) RestoreAllomorphChange(PristineProjectFixture pristine)
        {
            if (_allomorph is null)
            {
                var workDir = Path.Combine(_root, "allomorph-work");
                var snapshotDir = Path.Combine(_root, "allomorph-snapshot");
                try
                {
                    Guid entryId = Guid.Empty, form = Guid.Empty;
                    var ws = "";
                    var path = BuildProjectInWorkDir(pristine, workDir, cache =>
                    {
                        HeadingStyles(cache);
                        var seed = EmptySenseSeed.Add(cache, "pata");
                        entryId = seed.EntryId;
                        ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
                        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                        {
                            var created = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                            cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId).AlternateFormsOS.Add(created);
                            created.Form.set_String(cache.DefaultVernWs, "pata");
                            form = created.Guid;
                        });
                        SeededGdrs.SeedLinkedRecord(cache, "GDR-E", entryId);
                    });
                    const string draft = "allomorph-draft";
                    Assert.True(ProposalCommands.New(new(path, MotifProductVersion.CurrentText, draft, "Edit an allomorph"), TestActors.Person).Succeeded);
                    var composed = ProposalCommands.ComposeIntent(new(path, MotifProductVersion.CurrentText, draft, "compose-edit-allomorph-form",
                        System.Text.Json.JsonSerializer.Serialize(new
                        {
                            entry = CanonicalId.FromGuid(entryId).Value,
                            target = CanonicalId.FromGuid(form).Value,
                            writingSystem = ws,
                            expectedForm = "pata",
                            newForm = "pātaʔ",
                        })), TestActors.Person);
                    Assert.True(composed.Succeeded, composed.Refusal?.Message);
                    SnapshotDirectoryAtomic(workDir, path, snapshotDir);
                    _allomorph = (workDir, snapshotDir, path, CanonicalId.FromGuid(form).Value, draft);
                }
                catch
                {
                    TryDeleteDirectory(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            var entry = _allomorph.Value;
            return (RestoreDirectory(entry.SnapshotDir, entry.WorkDir), entry.Allomorph, entry.Draft);
        }

        private string RestoreTemplate(string name, PristineProjectFixture pristine, Action<LcmCache>? alsoSeed)
        {
            if (!_templates.TryGetValue(name, out var template))
            {
                var workDir = Path.Combine(_root, name + "-work");
                var snapshotDir = Path.Combine(_root, name + "-snapshot");
                try
                {
                    var path = BuildProjectInWorkDir(pristine, workDir, alsoSeed);
                    SnapshotDirectoryAtomic(workDir, path, snapshotDir);
                    template = (workDir, snapshotDir, path);
                    _templates[name] = template;
                }
                catch
                {
                    TryDeleteDirectory(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            return RestoreDirectory(template.SnapshotDir, template.WorkDir);
        }

        private static string BuildProjectInWorkDir(PristineProjectFixture pristine, string workDir, Action<LcmCache>? alsoSeed)
        {
            TryDeleteDirectory(workDir);
            string copiedPath;
            using (var cache = pristine.NewScratch())
            {
                SeededGdrs.Seed(cache);
                alsoSeed?.Invoke(cache);
                copiedPath = cache.ProjectId.Path;
                new FwDataProjectLoader().SavePrivate(cache);
            }
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            CopyDirectory(copiedDir, workDir);
            var path = Path.Combine(workDir, Path.GetFileName(copiedPath));
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
            return path;
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                TryDeleteDirectory(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                StoreFiles.DeleteOrphanSidecars(workStorePath);
                Directory.Delete(workDir, recursive: true);
            }
            CopyDirectory(snapshotDir, workDir);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            return workFwDataPath;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }

        public void Dispose()
        {
            try { TryDeleteDirectory(_root); }
            catch { /* best effort cleanup of test scratch */ }
        }
    }
    private const string Decision = "- chosen or other, I am choosing chosen, because it fits the evidence.";

    [Fact]
    public void ABodyOnlyFileStagesTheDiscussionAndShowAsOfPreviewsItWithoutChangingTheBaseline()
    {
        var path = ProjectWithGdrs();
        var before = Markdown(path, "GDR-1");

        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "replaced body"), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(["discussion"], staged.Value!.Fields);
        Assert.Equal(PendingChanges.DraftName, staged.Value.DraftName);
        Assert.Equal(before, Markdown(path, "GDR-1"));
        var preview = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: staged.Value.DraftName)).Value!;
        Assert.Equal("replaced body", Assert.Single(preview.Discussion).Runs.Single().Text);
        Assert.Equal(2, Show(path, "GDR-1").Discussion.Count);
    }

    [Fact]
    public void TheWholeRecordRoundTripsWithNothingToStageAndATitleEditStagesOneOperation()
    {
        var path = ProjectWithGdrs();
        var markdown = Markdown(path, "GDR-1");

        var same = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", markdown), TestActors.Person);
        Assert.True(same.Succeeded, same.Refusal?.Message);
        Assert.Empty(same.Value!.Fields);
        Assert.Equal(0, same.Value.OperationCount);

        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", markdown.Replace("title-1", "a better title", StringComparison.Ordinal)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(["title"], staged.Value!.Fields);
        Assert.Equal(1, staged.Value.OperationCount);
        Assert.Equal("a better title", GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: staged.Value.DraftName)).Value!.Record.Title);
        Assert.Equal("title-1", Show(path, "GDR-1").Record.Title);
    }

    [Fact]
    public void EveryDirectionIsShownAsRightToLeftAndRoundTripsThroughEditApplyAndShow()
    {
        var path = ProjectWithGdrs();
        var markdown = Markdown(path, "GDR-1");
        Assert.Contains("rightToLeft=1", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("p128", markdown, StringComparison.Ordinal);
        var unchanged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", markdown), TestActors.Person);
        Assert.True(unchanged.Succeeded, unchanged.Refusal?.Message);
        Assert.Equal(0, unchanged.Value!.OperationCount);

        // Flip the first paragraph's direction and add a right to left one.
        var body = new GdrMarkdownView(Show(path, "GDR-1"), "p").Fields.Single(field => field.Name == "discussion").Body;
        Assert.Contains("rightToLeft=1", body, StringComparison.Ordinal);
        var flipped = body.Replace("rightToLeft=1", "rightToLeft=0", StringComparison.Ordinal)
            + "\n\n::: {rightToLeft=1}\nnew right to left\n:::";
        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", flipped), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.True(Apply(path).Succeeded);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

        var shown = Show(path, "GDR-1");
        Assert.Equal([false, false, true], shown.Discussion.Select(paragraph => paragraph.RightToLeft));
        var after = Markdown(path, "GDR-1");
        Assert.Contains("rightToLeft=1", after, StringComparison.Ordinal);
        Assert.Contains("rightToLeft=0", after, StringComparison.Ordinal);
        Assert.DoesNotContain("p128", after, StringComparison.Ordinal);
        var again = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", after), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(0, again.Value!.OperationCount);
    }

    [Fact]
    public void AnUnchangedParagraphKeepsItsKeyAndOnlyTheChangedOneIsStaged()
    {
        var path = ProjectWithGdrs();
        var shown = Show(path, "GDR-1");
        var body = new GdrMarkdownView(shown, "p").Fields.Single(field => field.Name == "discussion").Body;

        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", body + "\n\nA new closing paragraph."), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var preview = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: staged.Value!.DraftName)).Value!;
        Assert.Equal(3, preview.Discussion.Count);
        Assert.Equal(shown.Discussion.Select(paragraph => paragraph.Key), preview.Discussion.Take(2).Select(paragraph => paragraph.Key));
        Assert.Equal("A new closing paragraph.", preview.Discussion[2].Runs.Single().Text);
    }

    [Fact]
    public void ATitleEditAppliesAndTheChangedTitleIsReadBackFromTheProject()
    {
        var path = ProjectWithGdrs();
        var markdown = Markdown(path, "GDR-2").Replace("title-2", "title-2 revised", StringComparison.Ordinal);
        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(["title"], staged.Value!.Fields);

        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

        Assert.Equal("title-2 revised", Show(path, "GDR-2").Record.Title);
    }

    [Fact]
    public void AnEditAppliesWithThePendingChangesAndIsReadBackFromTheProject()
    {
        var path = ProjectWithGdrs();
        Assert.True(GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", "first line\n\nsecond line"), TestActors.Person).Succeeded);

        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied, applied.Value.Summary);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

        Assert.Equal(["first line", "second line"], Show(path, "GDR-2").Discussion.Select(paragraph => paragraph.Runs.Single().Text));
    }

    [Fact]
    public void ADecisionIsAppendedUnderTheDecisionsHeadingInTheTemplateForm()
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var first = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "chosen", "other", "it fits the evidence"), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var second = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "x", "y", "z."), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);

        var preview = new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: second.Value!.DraftName)).Value!, "p")
            .Fields.Single(field => field.Name == "discussion").Body;
        Assert.Equal("### Decisions\n\n" + Decision + "\n- x or y, I am choosing x, because z.", preview.Replace("\\", "", StringComparison.Ordinal));
    }

    [Fact]
    public void TheClaimsCheckReadsASectionsDecisionsAsStagedWhileOpenAndRecordedOnceTheyAreInTheBaseline()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        Assert.All(GdrQuery.Check(new GdrCheckRequest(path, Claims: true, RunBlocks: false), TestActors.Person).Value!.Sections!,
            section => Assert.Equal((GdrSectionDecision.None, 0, 0), (section.Decision, section.Decisions, section.DecisionsStaged)));

        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "chosen", "other", "it fits the evidence"), TestActors.Person).Succeeded);
        var staged = GdrQuery.Check(new GdrCheckRequest(path, Claims: true, RunBlocks: false), TestActors.Person).Value!.Sections!;
        var two = staged.Single(section => section.Gdr == "GDR-2");
        Assert.Equal((GdrSectionDecision.Staged, 0, 1), (two.Decision, two.Decisions, two.DecisionsStaged));
        Assert.All(staged.Where(section => section.Gdr != "GDR-2"), section => Assert.Equal(GdrSectionDecision.None, section.Decision));

        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        var after = GdrQuery.Check(new GdrCheckRequest(path, Claims: true, RunBlocks: false), TestActors.Person).Value!.Sections!.Single(section => section.Gdr == "GDR-2");
        Assert.Equal((GdrSectionDecision.Recorded, 1, 0), (after.Decision, after.Decisions, after.DecisionsStaged));

        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "x", "y", "z."), TestActors.Person).Succeeded);
        var more = GdrQuery.Check(new GdrCheckRequest(path, Claims: true, RunBlocks: false), TestActors.Person).Value!.Sections!.Single(section => section.Gdr == "GDR-2");
        Assert.Equal((GdrSectionDecision.Staged, 1, 1), (more.Decision, more.Decisions, more.DecisionsStaged));
    }

    // Issue 675: the required section is an ordinary Guide section, so its id takes a decide line like any other.
    [Fact]
    public void ADecisionTargetsTheSpellingVariantsSectionByItsId()
    {
        const string title = "Spelling variants and non-standard forms";
        var path = ProjectWithGdrs(HeadingStyles);
        var body = "### How it works\n\nUnparsed attested forms are marked incorrect.\n\n### Grouping commands\n\n```motif-query\n" +
                   "id: variants\ntitle: Variant entries by type\n" +
                   "run: motif query forms --where kind=variant --group variant-type --examples 1000\n```\n";
        var added = GdrAddCommands.Add(new GdrAddRequest(path, title, Markdown: body, WritingSystem: "en"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        var id = added.Value!.Abbreviation;
        Assert.Equal(title, Show(path, id).Record.Title);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, id, "nitakuitika is incorrect",
            "nitakuitika parses", "it is a non-standard form of nitakuitikia"), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        var preview = new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, id, AsOf: decided.Value!.DraftName)).Value!, "p")
            .Fields.Single(field => field.Name == "discussion").Body.Replace("\\", "", StringComparison.Ordinal);
        Assert.Contains("### Decisions", preview, StringComparison.Ordinal);
        Assert.Contains("- nitakuitika is incorrect or nitakuitika parses, I am choosing nitakuitika is incorrect, because it is a non-standard form of nitakuitikia.",
            preview, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "b", "c")]
    [InlineData("a", " ", "c")]
    [InlineData("a", "b", "line one\nline two")]
    public void ADecisionNeedsEveryPartOnOneLine(string chosen, string over, string because)
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var refused = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", chosen, over, because), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrDecisionInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public void MarkdownThatCannotBeReadStagesNothing()
    {
        var path = ProjectWithGdrs();
        var header = Markdown(path, "GDR-1")[..(Markdown(path, "GDR-1").IndexOf("\n::: {field=", StringComparison.Ordinal) + 1)];
        string[] unreadable =
        [
            header.Replace("GDR-1", "GDR-9", StringComparison.Ordinal),
            header + "\n::: {field=bogus}\ntext\n:::\n",
            header + "\n::: {field=title}\ntext\n",
        ];

        foreach (var markdown in unreadable)
            Assert.Equal(RefusalCodes.GdrMarkdownInvalid, GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", markdown), TestActors.Person).Refusal!.Code);

        var pending = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
            (database, _) => CommandOutcome<string>.Success(new ProposalRepository(database).FindPendingChangesDraft()?.ProposalJson ?? "")).Value!;
        Assert.DoesNotContain("setParagraphs", pending, StringComparison.Ordinal);
    }

    [Fact]
    public void ANamedDraftMustExistAndTakesTheEdit()
    {
        var path = ProjectWithGdrs();

        var missing = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "text", "no-such-draft"), TestActors.Person);
        Assert.False(missing.Succeeded);
        Assert.Equal("draft.not-found", missing.Refusal!.Code);

        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, "guide-draft", null, null), TestActors.Person).Succeeded);
        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "text", "guide-draft"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal("guide-draft", staged.Value!.DraftName);
        Assert.Equal("text", Assert.Single(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: "guide-draft")).Value!.Discussion).Runs.Single().Text);
    }

    private const string Paragraphs = "Before the decisions.\n\nAfter the decisions.";

    [Fact]
    public void ADecisionAfterAStagedEditKeepsItAndASecondEditFromTheBaselineIsRefused()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var first = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", Paragraphs), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "a", "b", "e.g. it fits \\*well\\*"), TestActors.Person);
        Assert.True(decided.Succeeded, decided.Refusal?.Message);

        var preview = AsOf(path, "GDR-2", decided.Value!.DraftName);
        Assert.StartsWith(Paragraphs, preview.Replace("\\", "", StringComparison.Ordinal), StringComparison.Ordinal);
        var runs = string.Concat(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: decided.Value.DraftName)).Value!
            .Discussion.SelectMany(paragraph => paragraph.Runs).Select(run => run.Text));
        Assert.Contains("because e.g. it fits *well*.", runs, StringComparison.Ordinal);

        var lost = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", Markdown(path, "GDR-2")), TestActors.Person);
        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, lost.Refusal!.Code);
        Assert.Contains("--as-of", lost.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(preview, AsOf(path, "GDR-2", decided.Value.DraftName));

        var again = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2",
            preview.Replace("After the decisions.", "After the decisions, changed.", StringComparison.Ordinal)), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);
        var final = AsOf(path, "GDR-2", again.Value!.DraftName);
        Assert.Contains("changed", final, StringComparison.Ordinal);
        Assert.Contains("I am choosing a", final, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileFromTheBaselineWithANewParagraphIsRefusedWhenADecisionIsStaged()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "it fits"), TestActors.Person).Succeeded);
        var plain = new GdrMarkdownView(Show(path, "GDR-1"), "p").Fields.Single(field => field.Name == "discussion").Body;

        var refused = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", plain + "\n\nA new paragraph."), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, refused.Refusal!.Code);
        Assert.Contains("--as-of", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("I am choosing a", AsOf(path, "GDR-1", PendingChanges.DraftName), StringComparison.Ordinal);

        // Baseline paragraphs mentioning "decisions" or stopwords must never match the staged heading/decision.
        foreach (var addition in new[] { "We will revisit these decisions later.", "A note.", "A note on it." })
        {
            var alsoRefused = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", plain + "\n\n" + addition), TestActors.Person);
            Assert.False(alsoRefused.Succeeded, $"Expected refusal for: {addition}");
            Assert.Equal(RefusalCodes.GdrMarkdownInvalid, alsoRefused.Refusal!.Code);
            Assert.Contains("I am choosing a", AsOf(path, "GDR-1", PendingChanges.DraftName), StringComparison.Ordinal);
        }
    }

    private static readonly string[] StoredBlock =
        ["Before the block.", "```motif-query", "id: forms", "title: Forms", "run: motif query forms", "```", "After the block."];

    private static void SeedStoredBlock(LcmCache cache) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
    {
        var record = SeededGdrs.Records(cache).PossibilitiesOS.Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-2");
        record.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
        foreach (var line in StoredBlock)
        {
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            record.DiscussionOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(line, cache.DefaultAnalWs);
        }
    });

    [Fact]
    public void AStoredQueryBlockSurvivesANeighbouringEditAndADecisionUnchanged()
    {
        var path = shared.RestoreStoredBlock(pristine);
        var texts = (GdrShowResponse shown) => shown.Discussion.Select(paragraph => string.Concat(paragraph.Runs.Select(run => run.Text))).ToArray();
        Assert.Equal(StoredBlock, texts(Show(path, "GDR-2")));
        var body = new GdrMarkdownView(Show(path, "GDR-2"), "p").Fields.Single(field => field.Name == "discussion").Body;

        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", body.Replace("After the block.", "After, changed.", StringComparison.Ordinal)), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var afterEdit = texts(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: edited.Value!.DraftName)).Value!);
        Assert.Equal(StoredBlock[..6], afterEdit[..6]);
        Assert.Equal("After, changed.", afterEdit[6]);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "a", "b", "it fits"), TestActors.Person);
        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        var afterDecide = texts(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: decided.Value!.DraftName)).Value!);
        Assert.Equal(StoredBlock[..6], afterDecide[..6]);
        Assert.Contains("I am choosing a", string.Join("\n", afterDecide), StringComparison.Ordinal);
    }

    private static string PendingJson(string path) => ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
        (database, _) => CommandOutcome<string>.Success(new ProposalRepository(database).FindPendingChangesDraft()?.ProposalJson ?? "")).Value!;

    private static string[] StagedTexts(string path, string id, GdrEditResponse edited) =>
        GdrQuery.ShowWhole(new GdrShowRequest(path, id, AsOf: edited.DraftName)).Value!.Discussion
            .Select(paragraph => string.Concat(paragraph.Runs.Select(run => run.Text))).ToArray();

    [Fact]
    public void AStoredBlockIsShownAsARealFenceAndShowEditShowIsLossless()
    {
        var path = shared.RestoreStoredBlock(pristine);
        var markdown = Markdown(path, "GDR-2");

        Assert.Contains("\n```motif-query\nid: forms\ntitle: Forms\nrun: motif query forms\n```\n", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("\\`", markdown, StringComparison.Ordinal);
        var same = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown), TestActors.Person);
        Assert.True(same.Succeeded, same.Refusal?.Message);
        Assert.Empty(same.Value!.Fields);
        Assert.Equal(0, same.Value.OperationCount);
    }

    [Fact]
    public void FencedBlocksNextToProseAndHeadingsAreStoredAsOneParagraphPerLineAndTheAppParserReadsThem()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var blocks = "### Evidence\n\nBefore.\n\n```motif-query\nid: forms\ntitle: Forms\n\n\nrun: motif query forms\n```\n\n" +
            "Between.\n\n```motif-show\nquery: forms\nshow: table\n```\n\n### After\n\nEnd.";

        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", blocks), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Empty(staged.Value!.Warnings);
        var texts = StagedTexts(path, "GDR-2", staged.Value);
        Assert.Equal(["Evidence", "Before.", "```motif-query", "id: forms", "title: Forms", "", "", "run: motif query forms", "```",
            "Between.", "```motif-show", "query: forms", "show: table", "```", "After", "End."], texts);
        var found = SIL.Motif.Contract.Gdr.GuideQueryBlocks.Parse(string.Join("\n", texts));
        Assert.Equal("forms", Assert.Single(found.Queries).Id);
        Assert.Equal("forms", Assert.Single(found.Shows).Query);
        Assert.Empty(found.Diagnostics);
        var again = new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: staged.Value.DraftName)).Value!, "p")
            .Fields.Single(field => field.Name == "discussion").Body;
        Assert.Contains("```motif-query\nid: forms\ntitle: Forms\n\n\nrun: motif query forms\n```", again, StringComparison.Ordinal);
    }

    [Fact]
    public void AClaimBlockIsStoredLikeAQueryBlockAndTheBlockParserReadsItBack()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var blocks = "### Evidence\n\n```motif-query\nid: forms\ntitle: Forms\nrun: motif query words --in corpus:w.tsv --at file:g.fwdata --where 'form ~ \"a\"'\n```\n\n" +
            "```motif-claim\nid: a-words\nsays: Words with a take it.\nwords: forms\nexpect: morph(text:a)\n```";

        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", blocks), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var texts = StagedTexts(path, "GDR-2", staged.Value!);
        Assert.Contains("```motif-claim", texts);
        var found = SIL.Motif.Contract.Gdr.GuideQueryBlocks.Parse(string.Join("\n", texts));
        Assert.Equal("a-words", Assert.Single(found.Claims).Id);
        Assert.Empty(found.Diagnostics);
    }

    [Fact]
    public void AnOtherFenceIsRefusedByGuideAddAndByGuideEditWithNothingStaged()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        const string body = "### How it works\n\n```motif-claim\nid: a\nsays: s\nwords: w\nexpect: morph(text:a)\n```\n\n```text\nnot a block kind\n```\n";

        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Plural", Markdown: body, WritingSystem: "en"), TestActors.Person);
        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", body), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, added.Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, edited.Refusal!.Code);
        Assert.Contains("Only motif-query, motif-claim and motif-show blocks may be fenced", edited.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("setParagraphs", PendingJson(path), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("```\nbare\n```")]
    [InlineData("~~~text\nwave\n~~~")]
    [InlineData("```Motif-Claim\nid: a\nsays: s\nwords: w\nexpect: morph(text:a)\n```")]
    public void BareTildeAndCaseVariantFencesAreRefused(string fence)
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var body = "### How it works\n\n" + fence + "\n";

        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Plural", Markdown: body, WritingSystem: "en"), TestActors.Person);
        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", body), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, added.Refusal?.Code);
        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, edited.Refusal?.Code);
        Assert.DoesNotContain("setParagraphs", PendingJson(path), StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedBlockIsKeptAsPlainTextWithAWarningAndTamilProseAroundABlockSurvives()
    {
        var path = ProjectWithGdrs();
        var tamil = "தமிழ் உரை முன்பு.\n\n```motif-query\nid: forms\nrun: motif query forms\n```\n\nஉரை பின்பு.\n\n```motif-show\nshow: table\n```";

        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", tamil), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Contains(staged.Value!.Warnings, warning => warning.Contains("kept as plain text", StringComparison.Ordinal));
        Assert.Equal(["தமிழ் உரை முன்பு.", "```motif-query", "id: forms", "run: motif query forms", "```", "உரை பின்பு.",
            "```motif-show", "show: table", "```"], StagedTexts(path, "GDR-2", staged.Value));

        var unclosed = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "Text.\n\n```motif-show\nquery: forms"), TestActors.Person);
        Assert.True(unclosed.Succeeded, unclosed.Refusal?.Message);
        Assert.NotEmpty(unclosed.Value!.Warnings);
        Assert.Equal(["Text.", "```motif-show", "query: forms"], StagedTexts(path, "GDR-1", unclosed.Value));
    }

    private static void SeedLines(LcmCache cache, string abbreviation, params (string Text, int Ws, string? Style)[] lines) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var record = SeededGdrs.Records(cache).PossibilitiesOS.Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == abbreviation);
            record.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            foreach (var (text, ws, style) in lines)
            {
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                record.DiscussionOA.ParagraphsOS.Add(paragraph);
                var builder = TsStringUtils.MakeStrBldr();
                var props = TsStringUtils.MakePropsBldr();
                props.SetIntPropValues((int)FwTextPropType.ktptWs, 0, ws);
                if (style is not null) props.SetStrPropValue((int)FwTextPropType.ktptNamedStyle, style);
                builder.Replace(0, 0, text, props.GetTextProps());
                paragraph.Contents = builder.GetString();
            }
        });

    [Fact]
    public void AStoredBlockLineWithACharacterStyleOrAnotherWritingSystemIsNotLiftedAndRoundTripsUnchanged()
    {
        foreach (var odd in new[] { "style", "ws" })
        {
            var path = ProjectWithGdrs(cache =>
            {
                var analysis = cache.DefaultAnalWs;
                var other = odd == "ws" ? cache.DefaultVernWs : analysis;
                SeedLines(cache, "GDR-2", ("```motif-query", analysis, null), ("id: forms", analysis, null),
                    ("title: Forms", other, odd == "style" ? SeededGdrs.StrongStyle : null), ("run: motif query forms", analysis, null), ("```", analysis, null));
            });
            var markdown = Markdown(path, "GDR-2");

            Assert.DoesNotContain("\n```motif-query\n", markdown, StringComparison.Ordinal);
            Assert.Contains("motif-query", markdown, StringComparison.Ordinal);
            var same = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown), TestActors.Person);
            Assert.True(same.Succeeded, odd + ": " + same.Refusal?.Message);
            Assert.Equal(0, same.Value!.OperationCount);
        }
    }

    [Fact]
    public void BlocksAtTheStartAndEndAdjacentWithTrailingSpacesAndATildeFenceRoundTripUnchanged()
    {
        string[] lines = ["```motif-query", "id: forms", "title: Forms  ", "run: motif query forms", "```", "~~~motif-show", "query: forms", "show: table", "~~~"];
        var path = ProjectWithGdrs(cache => SeedLines(cache, "GDR-2", lines.Select(line => (line, cache.DefaultAnalWs, (string?)null)).ToArray()));
        var markdown = Markdown(path, "GDR-2");

        Assert.Contains("\n" + string.Join("\n", lines[..5]) + "\n\n" + string.Join("\n", lines[5..]) + "\n", markdown, StringComparison.Ordinal);
        var same = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown), TestActors.Person);
        Assert.True(same.Succeeded, same.Refusal?.Message);
        Assert.Equal(0, same.Value!.OperationCount);

        var other = ProjectWithGdrs();
        var staged = GdrEditCommands.Edit(new GdrEditRequest(other, "GDR-2", string.Join("\n", lines[..5]) + "\n" + string.Join("\n", lines[5..])), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(lines, StagedTexts(other, "GDR-2", staged.Value!));
    }

    [Fact]
    public void AnOtherCodeBlockIsStillRefusedWithNothingStaged()
    {
        var path = ProjectWithGdrs();

        var refused = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", "Before.\n\n```python\nprint(1)\n```"), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, refused.Refusal!.Code);
        Assert.Contains("nothing was staged", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("setParagraphs", PendingJson(path), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownSectionIsRefusedWithTheAddSectionLimitAndANoChangeEditIntoAMissingDraftIsRefused()
    {
        var path = ProjectWithGdrs();

        var unknown = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-99", "text"), TestActors.Person);
        Assert.Equal(RefusalCodes.GdrNotFound, unknown.Refusal!.Code);
        Assert.Contains("guide add", unknown.Refusal.Message, StringComparison.Ordinal);

        var noChange = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", Markdown(path, "GDR-1"), "no-such-draft"), TestActors.Person);
        Assert.Equal("draft.not-found", noChange.Refusal!.Code);
    }

    [Fact]
    public void ADecisionKeepsAFullStopAndWritesItsPartsAsGivenMarkdown()
    {
        var entry = GdrEditCommands.Entry(new GdrDecideRequest("p", "GDR-2", "a\\_b", "\\[c\\]", "see e.g."));

        Assert.Equal("- a\\_b or \\[c\\], I am choosing a\\_b, because see e.g.", entry);
        var body = "x\n\n### Decisions\n\n```text\n### Decisions\n\n\n- fenced\n```\n\n### Later";
        Assert.Equal("x\n\n### Decisions\n\n```text\n### Decisions\n\n\n- fenced\n```\n\n- new\n\n### Later",
            GdrEditCommands.WithDecision(body, "- new"));
    }

    [Fact]
    public void ADecisionPartWithAVernacularSpanStagesAVernacularRunAndShowReExportsTheSpan()
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "accept [alila]{.v}", "reject", "a [word]{.v} test"), TestActors.Person);
        Assert.True(decided.Succeeded, decided.Refusal?.Message);

        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: decided.Value!.DraftName)).Value!;
        var runs = shown.Discussion.SelectMany(paragraph => paragraph.Runs).ToArray();
        var vernacular = runs.Where(run => run.Text is "alila" or "word").ToArray();
        Assert.Equal(["alila", "alila", "word"], vernacular.Select(run => run.Text).ToArray());
        Assert.All(vernacular, run => Assert.Equal(shown.DefaultVernacular, run.WritingSystem));
        Assert.All(runs.Where(run => run.Text.Contains("because", StringComparison.Ordinal)), run => Assert.NotEqual(shown.DefaultVernacular, run.WritingSystem));
        var markdown = AsOf(path, "GDR-2", decided.Value.DraftName);
        Assert.Contains("- accept [alila]{.v} or reject, I am choosing accept [alila]{.v}, because a [word]{.v} test.", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEscapedBracketStaysLiteralAndPlainTextIsUnchanged()
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "a \\[b\\]", "c", "plain words"), TestActors.Person);
        Assert.True(decided.Succeeded, decided.Refusal?.Message);

        var text = string.Concat(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: decided.Value!.DraftName)).Value!
            .Discussion.SelectMany(paragraph => paragraph.Runs).Select(run => run.Text));
        Assert.Contains("a [b] or c, I am choosing a [b], because plain words.", text, StringComparison.Ordinal);
        Assert.Equal("- chosen or other, I am choosing chosen, because it fits the evidence.",
            GdrEditCommands.Entry(new GdrDecideRequest("p", "GDR-2", "chosen", "other", "it fits the evidence")));
    }

    [Theory]
    [InlineData("*a", "c", "d*", "--choosing and --because has an unbalanced marker", "--over")]
    [InlineData("a [b", "c", "d](http://x) e", "--choosing and --because has an unbalanced marker", "--over")]
    [InlineData("a", "_c", "d_", "--over and --because has an unbalanced marker", "--choosing")]
    [InlineData("`a", "b", "c`", "--choosing has an unbalanced marker", "--over")]
    [InlineData("a\\", "c", "d", "--choosing has an unbalanced marker", "--over")]
    [InlineData("a", "c", "[b]{ws=", "--because is not inline Markdown", "--over")]
    [InlineData("[a", "c", "b]{ws=en}", "--choosing and --because has an unbalanced marker", "--over")]
    public void AnUnbalancedMarkerThatWouldPairAcrossPartsIsRefusedNamingOnlyThoseParts(string chosen, string over, string because,
        string named, string notNamed)
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var refused = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", chosen, over, because), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrDecisionInvalid, refused.Refusal!.Code);
        Assert.StartsWith(named, refused.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(notNamed, refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("\\*", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a\\*b", "c", "d")]
    [InlineData("a \\_ b", "c \\` d", "e \\< f \\[ g \\\\ h")]
    [InlineData("*a*", "_b_", "**c**")]
    [InlineData("a < b", "<c", "d>")]
    [InlineData("[x]{.v}", "[y]{.v}", "[z]{.v}")]
    [InlineData("accept [alila]{ws=en}", "reject", "x")]
    [InlineData("plain words", "other words", "it fits.")]
    public void BalancedPartsAreStagedAndReadPartByPart(string chosen, string over, string because)
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", chosen, over, because), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
    }

    [Theory]
    [InlineData("a @ b", "c", "d")]
    [InlineData("@", "c", "d")]
    [InlineData("a", "b", "email me @ home")]
    [InlineData("a", "b", "mail@host or a<b or a <b or <")]
    [InlineData("a", "b", "trailing @")]
    [InlineData("<", "<", "<")]
    public void ABareAtSignOrAngleBracketThatOpensNothingIsLiteralText(string chosen, string over, string because)
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", chosen, over, because), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        var text = string.Concat(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: decided.Value!.DraftName)).Value!
            .Discussion.SelectMany(paragraph => paragraph.Runs).Select(run => run.Text));
        Assert.Contains(chosen + " or " + over + ", I am choosing " + chosen, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("see @smith2001", "b", "c", "choosing", 4, "@")]
    [InlineData("a", "b", "x @{cite} y", "because", 2, "@")]
    public void AnAmbiguousOpenerIsRefusedBeforeStagingNamingTheFieldTheOffsetAndTheEscape(string chosen, string over, string because,
        string field, int offset, string text)
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var before = Pending(path);

        var refused = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", chosen, over, because), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrDecisionInvalid, refused.Refusal!.Code);
        Assert.Equal(field, refused.Refusal.Facts["field"]);
        Assert.Equal(offset.ToString(System.Globalization.CultureInfo.InvariantCulture), refused.Refusal.Facts["offset"]);
        Assert.Equal(text, refused.Refusal.Facts["text"]);
        Assert.Contains("\\" + text[0], refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, Pending(path));
    }

    [Theory]
    [InlineData("see @smith2001", "b", "c", "choosing", 4, "@")]
    public void AnAmbiguousOpenerInALaterBatchRowRefusesTheWholeBatchNamingFieldAndOffset(string chosen, string over, string because,
        string field, int offset, string text)
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var before = Pending(path);
        var rows = new[]
        {
            new GdrDecisionRow(1, "GDR-2", "a", "b", "fine"),
            new GdrDecisionRow(2, "GDR-1", "a @ b", "c", "bare at is literal"),
            new GdrDecisionRow(3, "GDR-1", chosen, over, because),
        };

        var refused = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrDecisionsInvalid, refused.Refusal!.Code);
        Assert.Equal("3", refused.Refusal.Facts["row"]);
        Assert.Equal(field, refused.Refusal.Facts["field"]);
        Assert.Equal(offset.ToString(System.Globalization.CultureInfo.InvariantCulture), refused.Refusal.Facts["offset"]);
        Assert.Equal(text, refused.Refusal.Facts["text"]);
        Assert.Equal(before, Pending(path));
    }

    // Issue 1193: tam's live run was refused for a tag in --choosing that its scratch proof had not used.
    [Theory]
    [InlineData("the <NP> node", "b", "c")]
    [InlineData("a", "<b>bold</b> and <http://x.example>", "c")]
    [InlineData("a", "b", "an <NP> before <VP>")]
    public void ARawTagInADecisionIsEscapedAndStoredAsTheTextTyped(string chosen, string over, string because)
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", chosen, over, because), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: decided.Value!.DraftName)).Value!;
        var stored = string.Concat(shown.Discussion.SelectMany(paragraph => paragraph.Runs).Select(run => run.Text));
        Assert.Contains(chosen.Trim() + " or " + over.Trim() + ", I am choosing " + chosen.Trim(), stored, StringComparison.Ordinal);
        var body = new GdrMarkdownView(shown, "p").Fields.Single(field => field.Name == "discussion").Body;
        Assert.Contains(ProposalTextChecker.Normalize(chosen, inline: true), body, StringComparison.Ordinal);
        Assert.Contains("\\<", body, StringComparison.Ordinal);
    }

    // The same rule for a batch row, and a dry run that reports it without staging.
    [Fact]
    public void ADryRunReportsTheEscapedEntryComposeWouldStageAndStagesNothing()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var before = Pending(path);
        var rows = new[] { new GdrDecisionRow(1, "GDR-2", "the <NP> node", "b", "c") };

        var dry = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows, DryRun: true), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.False(dry.Value!.Staged);
        Assert.Equal("- the \\<NP> node or b, I am choosing the \\<NP> node, because c.", Assert.Single(dry.Value.Rows).Entry);
        Assert.Equal(before, Pending(path));
        var live = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);
        Assert.True(live.Succeeded, live.Refusal?.Message);
        Assert.Equal(dry.Value.Rows[0].Entry, live.Value!.Rows[0].Entry);
    }

    // Issue 1193: one Markdown rule. A decision part is normalised by the checker a Rationale and a finalize use.
    [Fact]
    public void ADecisionPartIsNormalisedByTheSharedProposalTextRule()
    {
        const string raw = "the <NP> and <b>x</b> node";
        var entry = GdrEditCommands.Entry(new GdrDecideRequest("p", "GDR-2", ProposalTextChecker.Normalize(raw, inline: true), "b", "c"));
        Assert.Equal("- the \\<NP> and \\<b>x\\</b> node or b, I am choosing the \\<NP> and \\<b>x\\</b> node, because c.", entry);
        Assert.Equal(ProposalTextChecker.Normalize(raw), ProposalTextChecker.Normalize(raw, inline: true));
        Assert.Equal(ProposalTextChecker.Check(raw, null, null).Text, ProposalTextChecker.Normalize(raw));
    }

    [Fact]
    public void ALoneMarkerInOnePartMakesNoEmphasisWithAnother()
    {
        var path = ProjectWithGdrs(HeadingStyles);

        Assert.False(GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "*a", "c", "d*"), TestActors.Person).Succeeded);
        var escaped = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "a \\* b", "c", "d \\* e"), TestActors.Person);
        Assert.True(escaped.Succeeded, escaped.Refusal?.Message);
        var runs = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2", AsOf: escaped.Value!.DraftName)).Value!
            .Discussion.SelectMany(paragraph => paragraph.Runs).ToArray();
        Assert.Contains("a * b or c, I am choosing a * b, because d * e.", string.Concat(runs.Select(run => run.Text)), StringComparison.Ordinal);
        Assert.All(runs.Where(run => run.Text.Contains("b or c", StringComparison.Ordinal)), run => Assert.Equal(runs[^1].Properties, run.Properties));
    }

    [Theory]
    [InlineData("# heading", "b", "c")]
    [InlineData("a", "- item", "c")]
    [InlineData("a", "b", "> quote")]
    [InlineData("a", "b", "```")]
    public void ADecisionPartThatWouldBeABlockIsRefused(string chosen, string over, string because)
    {
        var path = ProjectWithGdrs(HeadingStyles);

        var refused = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", chosen, over, because), TestActors.Person);

        Assert.Equal(RefusalCodes.GdrDecisionInvalid, refused.Refusal!.Code);
        Assert.Contains("inline", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShowAsOfRefusesAnUnknownDraft()
    {
        var path = ProjectWithGdrs();

        var refused = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: "nothing-here"));

        Assert.Equal("draft.not-found", refused.Refusal!.Code);
    }

    [Fact]
    public void OnlyGuideSectionEditsAndNotesAreExemptFromTheAutonomousGate()
    {
        var guide = CanonicalId.Mint();
        var other = CanonicalId.Mint();
        var sections = new Lazy<IReadOnlyList<GdrSummary>>(() => [new GdrSummary(guide.Value, "GDR-1", "Title", "")]);
        bool Exempt(params OperationEnvelope[] operations) => OperationParseImpact.IsExempt(
            new SIL.Motif.Contract.Projects.ProjectLocator("/none/project.fwdata", "project"), operations, gdrSummaries: sections);
        OperationEnvelope Op(string kind, CanonicalId target) => new(CanonicalId.Mint(), kind, target: target,
            after: System.Text.Json.JsonSerializer.SerializeToElement(new { }));

        Assert.True(Exempt(Op(TextParagraphsOperationKinds.Set, guide), Op(CmPossibilityNameOperationKinds.SetName, guide)));
        Assert.True(Exempt(Op(EditTextNotesOperationKinds.Set, other)));
        Assert.False(Exempt(Op(TextParagraphsOperationKinds.Set, other)));
        Assert.False(Exempt(Op(TextParagraphsOperationKinds.Set, guide), Op(CmPossibilityAbbreviationOperationKinds.SetAbbreviation, guide)));
        Assert.False(Exempt());

        // A source create targets the project, not a section: it only writes the Guide's list of sources.
        var source = Op(GuideSourceOperationKinds.Create, other);
        Assert.True(Exempt(source));
        Assert.True(Exempt(source, Op(TextParagraphsOperationKinds.Set, guide)));
        Assert.False(Exempt(source, Op(PhPhonDataNaturalClassesOperationKinds.Create, other)));
    }

    [Fact]
    public void GuideProseAndEntryBibliographyEditsDoNotShiftBaselineSemanticDigest()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var record = SeededGdrs.Records(cache);
        ILexEntry entry = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var stem = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(stem,
                TsStringUtils.MakeString("bago", cache.DefaultVernWs), "new", new SandboxGenericMSA { MsaType = MsaType.kStem });
        });
        var initial = BaselineSemanticDigest.Compute(cache);

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var section = record.PossibilitiesOS[0];
            section.Name.set_String(cache.DefaultAnalWs, "Renamed title");
            var para = (IStTxtPara)section.DiscussionOA.ParagraphsOS[0];
            para.Contents = TsStringUtils.MakeString("Edited guide prose with more detail.", cache.DefaultAnalWs);
            entry.Bibliography.set_String(cache.DefaultAnalWs, "smith2020@p42");
        });
        Assert.Equal(initial, BaselineSemanticDigest.Compute(cache));

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            entry.CitationForm.set_String(cache.DefaultVernWs, "bagok"));
        Assert.NotEqual(initial, BaselineSemanticDigest.Compute(cache));

        // Ambiguity Patterns live under Guide sections and must still invalidate the Baseline digest.
        var withEntry = BaselineSemanticDigest.Compute(cache);
        ICmPossibility pattern = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var section = record.PossibilitiesOS[0];
            pattern = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            section.SubPossibilitiesOS.Add(pattern);
            pattern.Name.set_String(cache.DefaultAnalWs, SIL.Motif.Contract.Gdr.GuidePatternBlock.NamePrefix + "test");
            pattern.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var open = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            pattern.DiscussionOA.ParagraphsOS.Add(open);
            open.Contents = TsStringUtils.MakeString(SIL.Motif.Contract.Gdr.GuidePatternBlock.OpeningFence, cache.DefaultAnalWs);
            var body = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            pattern.DiscussionOA.ParagraphsOS.Add(body);
            body.Contents = TsStringUtils.MakeString("state: approved", cache.DefaultAnalWs);
        });
        var withPattern = BaselineSemanticDigest.Compute(cache);
        Assert.NotEqual(withEntry, withPattern);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            ((IStTxtPara)pattern.DiscussionOA.ParagraphsOS[1]).Contents =
                TsStringUtils.MakeString("state: revised", cache.DefaultAnalWs));
        Assert.NotEqual(withPattern, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void AppendBibliographyOnlyProposalsAreExemptFromTheAutonomousTrialGate()
    {
        var path = ProjectWithGdrs();
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var target = CanonicalId.Mint();
        OperationEnvelope Op(string kind) => new(CanonicalId.Mint(), kind, target: target,
            after: System.Text.Json.JsonSerializer.SerializeToElement(new { }));

        Assert.True(AutonomousTrialGate.ExemptOperations(project, [Op(AttributionOperationKinds.AppendToBibliography)]));
        Assert.False(AutonomousTrialGate.ExemptOperations(project,
            [Op(AttributionOperationKinds.AppendToBibliography), Op(LexEntryCitationFormOperationKinds.SetCitationForm)]));
    }

    [Theory]
    [InlineData(PhSegmentRuleNameOperationKinds.SetName)]
    [InlineData(PhSegmentRuleNameOperationKinds.ClearName)]
    [InlineData(MoInflAffixTemplateNameOperationKinds.SetName)]
    [InlineData(MoInflAffixTemplateNameOperationKinds.ClearName)]
    public void StratumNamedRenamesStayAllowedUnderCleanupAndGuideButNeedATrial(string kind)
    {
        var draft = new DraftDocument
        {
            Operations = [new DraftOperation { OperationId = CanonicalId.Mint().Value, Kind = kind, Target = CanonicalId.Mint().Value }],
        };
        BlackRecordView Exemption(string category) => new(BlackRecords.NotApplicable, null, null, [], category, "Rename", null);

        Assert.Null(BlackRecords.FirstViolation(Exemption(BlackRecords.Cleanup), draft));
        Assert.Null(BlackRecords.FirstViolation(Exemption(BlackRecords.Guide), draft));
        Assert.NotNull(BlackRecords.FirstViolation(Exemption(BlackRecords.Lexicon), draft));
        Assert.False(AutonomousTrialGate.IsExemptWithoutProject([new OperationEnvelope(CanonicalId.Mint(), kind,
            target: CanonicalId.Mint(), after: System.Text.Json.JsonSerializer.SerializeToElement(new { }))]));
    }

    [Fact]
    public void ParseNeutralMetadataAndDisplayLabelProposalsAreExemptFromTheAutonomousTrialGate()
    {
        var path = ProjectWithGdrs();
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var target = CanonicalId.Mint();
        OperationEnvelope Op(string kind, object? after = null) => new(CanonicalId.Mint(), kind, target: target,
            after: System.Text.Json.JsonSerializer.SerializeToElement(after ?? new { }));

        string[] exemptKinds =
        [
            CatalogSourceIdOperationKinds.Set,
            CatalogSourceIdOperationKinds.Clear,
            LexicalSenseOperationKinds.SetGloss,
            LexicalSenseOperationKinds.ClearGloss,
            .. BlackRecords.ParseNeutralGrammarLabelKinds,
        ];
        foreach (var kind in exemptKinds)
        {
            Assert.True(AutonomousTrialGate.IsExemptWithoutProject([Op(kind)]), kind);
            Assert.True(AutonomousTrialGate.ExemptOperations(project, [Op(kind)]), kind);
            Assert.False(AutonomousTrialGate.ExemptOperations(project,
                [Op(kind), Op(LexEntryCitationFormOperationKinds.SetCitationForm)]), kind);
        }
        foreach (var kind in BlackRecords.ParseNeutralGrammarLabelKinds)
            Assert.Equal(SIL.Motif.Commands.Affected.MarkFamily.Inert, SIL.Motif.Commands.Affected.MarkRules.For(kind)?.Family);
        Assert.False(AutonomousTrialGate.IsExemptWithoutProject([Op(PhNaturalClassAbbreviationOperationKinds.SetAbbreviation)]));
        Assert.False(AutonomousTrialGate.IsExemptWithoutProject([Op(PhNaturalClassAbbreviationOperationKinds.ClearAbbreviation)]));

        var inflPayload = new TextRichStringPayload("MoInflClass.Description", "en",
            [new TextRun("note", "en")], new("", SIL.Motif.Contract.Responses.TextRunsDigest.Of([])));
        var inflDescription = Op(TextRichStringOperationKinds.Set, inflPayload.ToJson());
        var otherPayload = new TextRichStringPayload("LexEntry.CitationForm", "en",
            [new TextRun("form", "en")], new("", SIL.Motif.Contract.Responses.TextRunsDigest.Of([])));
        var otherRichString = Op(TextRichStringOperationKinds.Set, otherPayload.ToJson());
        Assert.True(AutonomousTrialGate.IsExemptWithoutProject([inflDescription]));
        Assert.True(AutonomousTrialGate.IsExemptWithoutProject(
            [Op(CatalogSourceIdOperationKinds.Set), Op(LexicalSenseOperationKinds.SetGloss),
                Op(MoInflClassNameOperationKinds.SetName), inflDescription]));
        Assert.False(AutonomousTrialGate.IsExemptWithoutProject([otherRichString]));
        Assert.False(AutonomousTrialGate.IsExemptWithoutProject([inflDescription, otherRichString]));
    }

    [Fact]
    public void GuideEditOfALaterSectionSucceedsAfterGuideAddAfterInTheSameDraft()
    {
        var path = ProjectWithGdrs();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "0.1.0", "shift-edit", "add then edit"),
            TestActors.Person).Succeeded);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Inserted", After: "GDR-1",
            Markdown: "New body.", Draft: "shift-edit"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        var markdown = Markdown(path, "GDR-2").Replace("title-2", "title-2 revised", StringComparison.Ordinal);
        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown, Draft: "shift-edit"),
            TestActors.Person);

        Assert.True(edited.Succeeded, edited.Refusal?.Message);
    }

    [Fact]
    public void ExternalReorderStillRefusesGuideEditEvenWhenDraftAddsASection()
    {
        var path = ProjectWithGdrs();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "0.1.0", "ext-reorder", "add then external reorder"),
            TestActors.Person).Succeeded);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Inserted", After: "GDR-1",
            Markdown: "New body.", Draft: "ext-reorder"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var markdown = Markdown(path, "GDR-2").Replace("title-2", "title-2 revised", StringComparison.Ordinal);

        // Externally move GDR-2 ahead of GDR-1 in the saved project without recapturing the Baseline.
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, lease))
        {
            var list = SeededGdrs.Records(cache);
            var second = list.PossibilitiesOS.Single(item =>
                item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-2");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                list.PossibilitiesOS.Insert(0, second));
            new FwDataProjectLoader().Save(cache);
        }

        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown, Draft: "ext-reorder"),
            TestActors.Person);

        Assert.False(edited.Succeeded);
        Assert.Equal(RefusalCodes.GdrRecordMoved, edited.Refusal!.Code);
    }

    private static void HeadingStyles(LcmCache cache) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
    {
        foreach (var name in new[] { "Heading 3", "Bulleted List" })
        {
            if (cache.LangProject.StylesOC.Any(style => style.Name == name)) continue;
            var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
            cache.LangProject.StylesOC.Add(style);
            style.Name = name;
            style.Type = StyleType.kstParagraph;
        }
    });

    private static GdrShowResponse Show(string path, string id)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return shown.Value!;
    }

    private static string Markdown(string path, string id) => new GdrMarkdownView(Show(path, id), Path.GetFileNameWithoutExtension(path)).Text;

    private static string AsOf(string path, string id, string draft) =>
        new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, id, AsOf: draft)).Value!, Path.GetFileNameWithoutExtension(path))
            .Fields.Single(field => field.Name == "discussion").Body;

    private static CommandOutcome<ApplyPendingResult> Apply(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            return PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static string Pending(string path) => ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
        (database, _) => CommandOutcome<string>.Success(new ProposalRepository(database).FindPendingChangesDraft()?.ProposalJson ?? "")).Value!;

    [Fact]
    public void ABatchStagesEveryRowUnderItsSectionInFileOrder()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var rows = GdrEditCommands.ParseDecisions(
            "{\"section\":\"GDR-2\",\"choosing\":\"a\",\"over\":\"b\",\"because\":\"one\"}\n\n" +
            "{\"section\":\"GDR-1\",\"choosing\":\"c\",\"over\":\"d\",\"because\":\"two\"}\n" +
            "{\"section\":\"GDR-2\",\"choosing\":\"e\",\"over\":\"f\",\"because\":\"three.\"}\n");
        Assert.True(rows.Succeeded, rows.Refusal?.Message);
        Assert.Equal([1, 3, 4], rows.Value!.Select(row => row.Row).ToArray());

        var staged = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows.Value!), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.True(staged.Value!.Staged);
        Assert.Equal(["GDR-2", "GDR-1", "GDR-2"], staged.Value.Rows.Select(row => row.Abbreviation).ToArray());
        var two = AsOf(path, "GDR-2", staged.Value.DraftName).Replace("\\", "", StringComparison.Ordinal);
        Assert.Contains("- a or b, I am choosing a, because one.\n- e or f, I am choosing e, because three.", two, StringComparison.Ordinal);
        Assert.Contains("- c or d, I am choosing c, because two.", AsOf(path, "GDR-1", staged.Value.DraftName).Replace("\\", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a citation", "see @smith2001")]
    public void ABadRowRefusesTheWholeBatchNamesItsLineAndStagesNothing(string why, string bad)
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var jsonl = "{\"section\":\"GDR-2\",\"choosing\":\"a\",\"over\":\"b\",\"because\":\"fine\"}\n" +
                    "{\"section\":\"GDR-1\",\"choosing\":\"" + bad.Replace("\"", "\\\"", StringComparison.Ordinal) + "\",\"over\":\"d\",\"because\":\"two\"}\n";
        var rows = GdrEditCommands.ParseDecisions(jsonl).Value!;
        var before = Pending(path);

        var refused = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);

        Assert.False(refused.Succeeded, why);
        Assert.Equal(RefusalCodes.GdrDecisionsInvalid, refused.Refusal!.Code);
        Assert.Equal("2", refused.Refusal.Facts["row"]);
        Assert.Contains("Line 2", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was staged", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, Pending(path));
    }

    [Fact]
    public void AnUnknownSectionOrAnUnreadableLineRefusesTheBatchWithItsRow()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var missing = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, [new GdrDecisionRow(7, "GDR-99", "a", "b", "c")]), TestActors.Person);
        Assert.Equal(RefusalCodes.GdrNotFound, missing.Refusal!.Code);
        Assert.Equal("7", missing.Refusal.Facts["row"]);

        foreach (var (text, line) in new[]
        {
            ("{\"section\":\"GDR-2\",\"choosing\":\"a\"}", "1"),
            ("{\"section\":\"GDR-2\",\"choosing\":\"a\",\"over\":\"b\",\"because\":\"c\"}\nnot json", "2"),
            ("{\"section\":\"GDR-2\",\"choosing\":\"a\",\"over\":\"b\",\"because\":\"c\",\"nonsense\":\"1\"}", "1"),
            ("{\"section\":\"GDR-2\",\"choosing\":1,\"over\":\"b\",\"because\":\"c\"}", "1"),
        })
        {
            var parsed = GdrEditCommands.ParseDecisions(text);
            Assert.Equal(RefusalCodes.GdrDecisionsInvalid, parsed.Refusal!.Code);
            Assert.Equal(line, parsed.Refusal.Facts["row"]);
        }
        Assert.Equal(RefusalCodes.GdrDecisionsInvalid, GdrEditCommands.ParseDecisions("\n \n").Refusal!.Code);
    }

    [Fact]
    public void ADryRunReportsEachRowAndStagesNothing()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var before = Pending(path);

        var dry = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, [new GdrDecisionRow(1, "GDR-2", "a", "b", "c")], DryRun: true), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.False(dry.Value!.Staged);
        Assert.Equal("- a or b, I am choosing a, because c.", Assert.Single(dry.Value.Rows).Entry);
        Assert.Equal(before, Pending(path));
    }

    [Fact]
    public void ALateFailureWhileStagingLeavesNoSectionStaged()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        var good = GdrMarkdownImport.Read(Show(path, "GDR-1"), "p", "first body").Edits!;
        var moved = GdrMarkdownImport.Read(Show(path, "GDR-2"), "p", "second body").Edits! with { Identity = new GdrMarkdownIdentity("GDR-99", null, 0) };

        var refused = ProposalCommands.StageGdrMarkdownBatch(path, [good, moved], TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.DoesNotContain("first body", Pending(path), StringComparison.Ordinal);
        Assert.True(ProposalCommands.StageGdrMarkdownBatch(path, [good], TestActors.Person).Succeeded);
        Assert.Contains("first body", Pending(path), StringComparison.Ordinal);
    }

    [Fact]
    public void RungAndTriedAreWrittenIntoTheReasonAndTheOptionSetAside()
    {
        var rows = GdrEditCommands.ParseDecisions(
            "{\"section\":\"GDR-2\",\"choosing\":\"a\",\"tried\":\"b, c\",\"because\":\"r\",\"rung\":\"2\"}\n" +
            "{\"section\":\"GDR-2\",\"choosing\":\"a\",\"over\":\"x\",\"tried\":\"y\",\"because\":\"r\"}\n").Value!;

        Assert.Equal(("b, c", "r (rung: 2)"), (rows[0].Over, rows[0].Because));
        Assert.Equal("x (tried: y)", rows[1].Over);
        Assert.Contains("lacks the key \"over\"", GdrEditCommands.ParseDecisions("{\"section\":\"GDR-2\",\"choosing\":\"a\",\"because\":\"r\"}").Refusal!.Message, StringComparison.Ordinal);
    }

    private static readonly Guid ProposalWordform = Guid.NewGuid();

    // GDR-W links the wordform the Proposal changes; GDR-2 links nothing.
    private string ProjectWithAWordformChange()
    {
        var (path, wordform) = shared.RestoreWordformChange(pristine);
        _wordform = wordform;
        return path;
    }

    private string _wordform = "";

    [Fact]
    public void ADecisionUnderASectionThatLinksNoneOfTheProposalsObjectsNamesThemInTypedFields()
    {
        var path = ProjectWithAWordformChange();

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "a", "b", "it fits"), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal(1, decided.Value!.UnlinkedProposalObjectCount);
        var named = Assert.Single(decided.Value.UnlinkedProposalObjects);
        Assert.Equal(_wordform, named.Id);
        Assert.NotEmpty(named.OperationKinds);
        JsonAssert.HasMember(System.Text.Json.JsonSerializer.Serialize(decided.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)), "unlinkedProposalObjectCount", 1);
    }

    [Fact]
    public void ADecisionUnderASectionThatLinksAProposalObjectGivesNoWarning()
    {
        var path = ProjectWithAWordformChange();

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-W", "a", "b", "it fits"), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal(0, decided.Value!.UnlinkedProposalObjectCount);
        Assert.Empty(decided.Value.UnlinkedProposalObjects);
    }

    [Fact]
    public void ADecisionWhenTheProposalChangesNoObjectGivesNoWarning()
    {
        var path = ProjectWithGdrs(HeadingStyles);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "it fits"), TestActors.Person).Succeeded);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "c", "d", "it fits"), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal(0, decided.Value!.UnlinkedProposalObjectCount);
    }

    [Fact]
    public void AWarningDoesNotRefuseAndABatchWarnsPerRowBySection()
    {
        var path = ProjectWithAWordformChange();
        var rows = GdrEditCommands.ParseDecisions(
            "{\"section\":\"GDR-2\",\"choosing\":\"a\",\"over\":\"b\",\"because\":\"one\"}\n" +
            "{\"section\":\"GDR-W\",\"choosing\":\"c\",\"over\":\"d\",\"because\":\"two\"}\n").Value!;

        var dry = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows, DryRun: true), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Equal([1, 0], dry.Value!.Rows.Select(row => row.UnlinkedProposalObjectCount).ToArray());
        Assert.Equal(_wordform, Assert.Single(dry.Value.Rows[0].UnlinkedProposalObjects).Id);
        Assert.True(GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person).Succeeded);
    }

    // GDR-E links the entry that owns the allomorph the Draft edits.
    private string ProjectWithAnAllomorphChange(out string allomorph, out string draft)
    {
        string path;
        (path, allomorph, draft) = shared.RestoreAllomorphChange(pristine);
        return path;
    }

    [Fact]
    public void ADecisionUnderTheSectionThatLinksAnAllomorphsEntryGivesNoWarning()
    {
        var path = ProjectWithAnAllomorphChange(out _, out var draft);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-E", "a", "b", "it fits", draft), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal(0, decided.Value!.UnlinkedProposalObjectCount);
        Assert.Empty(decided.Value.UnlinkedProposalObjects);
    }

    [Fact]
    public void ADecisionUnderASectionThatLinksNeitherAnAllomorphNorItsEntryStillWarns()
    {
        var path = ProjectWithAnAllomorphChange(out var allomorph, out var draft);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "a", "b", "it fits", draft), TestActors.Person);

        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal(allomorph, Assert.Single(decided.Value!.UnlinkedProposalObjects).Id);
    }

    [Fact]
    public void AnInflectionClassOpensItsCategoryAndAnAllomorphItsEntry()
    {
        Guid category = Guid.Empty, inflectionClass = Guid.Empty;
        var path = ProjectWithGdrs(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            var created = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(created);
            category = pos.Guid;
            inflectionClass = created.Guid;
        }));

        var targets = GdrQuery.LinkTargets(path, [inflectionClass, Guid.NewGuid()]);

        Assert.Equal(category, targets[inflectionClass]);
        Assert.Single(targets);
    }

    [Fact]
    public void OtherGuideSectionEditsAreNotObjectsTheProposalChanges()
    {
        var section = Show(ProjectWithGdrs(), "GDR-2");
        var other = CanonicalId.Mint();
        var operations = new[]
        {
            new OperationEnvelope(CanonicalId.Mint(), CmPossibilityNameOperationKinds.SetName, target: CanonicalId.Parse(section.Record.Id)),
            new OperationEnvelope(CanonicalId.Mint(), CmPossibilityNameOperationKinds.SetName, target: other),
        };

        Assert.Equal([], GdrDecisionLinks.Unlinked(section, operations));
    }

    [Fact]
    public void ASectionWithAStagedLinkCanBeExportedEditedAndStagedAgain()
    {
        Guid linkedEntry = Guid.Empty;
        var path = ProjectWithGdrs(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.Form.set_String(cache.DefaultVernWs, "kapi");
            linkedEntry = entry.Guid;
        }));
        var url = SIL.TextEditing.Markdown.SilfwUrl.Build(linkedEntry, "lexiconEdit");
        var baseline = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1"),
            Path.GetFileNameWithoutExtension(path), TestActors.Person);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var end = baseline.Value!.LastIndexOf("\n:::\n", StringComparison.Ordinal);
        var withLink = baseline.Value![..end] + $"\n\nSee [kapi]({url}) for details." + baseline.Value![end..];
        var first = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", withLink), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var draft = first.Value!.DraftName;

        var exported = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1", AsOf: draft),
            Path.GetFileNameWithoutExtension(path), TestActors.Person);
        Assert.True(exported.Succeeded, exported.Refusal?.Message);

        var sameAgain = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", exported.Value!, draft), TestActors.Person);
        Assert.True(sameAgain.Succeeded, sameAgain.Refusal?.Message);

        var changed = exported.Value!.Replace("for details.", "for updated details.", StringComparison.Ordinal);
        Assert.NotEqual(exported.Value, changed);
        var second = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", changed, draft), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);

        var exportedLink = $"/objects/{linkedEntry:D}";
        var linkLine = exported.Value!.Split('\n').Single(line => line.Contains(exportedLink, StringComparison.Ordinal));
        var proseReplacedSameLink = exported.Value!.Replace(
            linkLine, $"Compare [entry]({exportedLink}){{tool=lexiconEdit}} elsewhere.", StringComparison.Ordinal);
        Assert.NotEqual(exported.Value, proseReplacedSameLink);
        var third = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", proseReplacedSameLink, draft), TestActors.Person);
        Assert.True(third.Succeeded, third.Refusal?.Message);

        var otherUrl = SIL.TextEditing.Markdown.SilfwUrl.Build(Guid.NewGuid(), "lexiconEdit");
        var staleOtherLink = baseline.Value![..end] + $"\n\nUnrelated [note]({otherUrl}) paragraph." + baseline.Value![end..];
        var refused = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", staleOtherLink, draft), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public void AStagedParagraphWithVernacularSpanOrExpandedProseCanBeExportedRewordedAndStagedAgain()
    {
        var path = ProjectWithGdrs();
        var projectName = Path.GetFileNameWithoutExtension(path);
        var baseline = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1"), projectName, TestActors.Person);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var end = baseline.Value!.LastIndexOf("\n:::\n", StringComparison.Ordinal);

        // Vernacular span paragraph reworded heavily (keeping [m-]{.v} / its exported form).
        var stagedVern = baseline.Value![..end] + "\n\nPrefix [m-]{.v} marks class 1." + baseline.Value![end..];
        var first = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", stagedVern), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var draft = first.Value!.DraftName;

        var exported = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1", AsOf: draft), projectName, TestActors.Person);
        Assert.True(exported.Succeeded, exported.Refusal?.Message);
        var originalLine = exported.Value!.Split('\n').Single(line => line.Contains("class 1", StringComparison.Ordinal));
        var spanToken = System.Text.RegularExpressions.Regex.Match(originalLine, @"\[m-\]\{[^}]+\}").Value;
        Assert.NotEmpty(spanToken);
        var rewordedLine = $"Use {spanToken} for singular animate nouns.";
        var reworded = exported.Value!.Replace(originalLine, rewordedLine, StringComparison.Ordinal);
        Assert.NotEqual(exported.Value, reworded);

        var second = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", reworded, draft), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        var afterSecond = AsOf(path, "GDR-1", draft);
        Assert.Contains("singular animate nouns", afterSecond, StringComparison.Ordinal);
        Assert.DoesNotContain("class 1", afterSecond, StringComparison.Ordinal);

        // Plain prose paragraph expanded past 2x length (overlapping >50% of the shorter original).
        var shortLine = "Short note on vowel harmony.";
        var stagedShort = baseline.Value![..end] + "\n\n" + shortLine + baseline.Value![end..];
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, "prose-reword", "reword"), TestActors.Person).Succeeded);
        var third = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", stagedShort, "prose-reword"), TestActors.Person);
        Assert.True(third.Succeeded, third.Refusal?.Message);
        var exportedShort = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1", AsOf: "prose-reword"), projectName, TestActors.Person);
        Assert.True(exportedShort.Succeeded, exportedShort.Refusal?.Message);
        var expanded = "Vowel harmony governs stem-final affixes in every derived and inflected form of the verb.";
        var rewordedShort = exportedShort.Value!.Replace(shortLine, expanded, StringComparison.Ordinal);
        Assert.NotEqual(exportedShort.Value, rewordedShort);
        var fourth = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", rewordedShort, "prose-reword"), TestActors.Person);
        Assert.True(fourth.Succeeded, fourth.Refusal?.Message);
        var afterFourth = AsOf(path, "GDR-1", "prose-reword");
        Assert.Contains("stem-final affixes", afterFourth, StringComparison.Ordinal);
        Assert.DoesNotContain("Short note", afterFourth, StringComparison.Ordinal);
    }

    [Fact]
    public void GuideEditAndFinalizeWarnOnMissingObjectLinkButPassCreatedAndWarnOnDeleted()
    {
        Guid doomedRule = Guid.Empty;
        string analysisWs = "en";
        var path = ProjectWithGdrs(cache =>
        {
            analysisWs = cache.ServiceLocator.WritingSystemManager.Get(cache.DefaultAnalWs).Id;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
                rule.Name.set_String(cache.DefaultAnalWs, "raise");
                doomedRule = rule.Guid;
            });
        });
        var projectName = Path.GetFileNameWithoutExtension(path);

        // 1. Mistyped / missing GUID in a text-only Draft warns on guide edit and finalize.
        var missingGuid = Guid.NewGuid();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, "bad-link", "bad link"), TestActors.Person).Succeeded);
        var baseline = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1"), projectName, TestActors.Person);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var end = baseline.Value!.LastIndexOf("\n:::\n", StringComparison.Ordinal);
        var badMd = baseline.Value![..end] + $"\n\nSee [The causative](/objects/{missingGuid:D})." + baseline.Value![end..];
        var badEdit = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", badMd, "bad-link"), TestActors.Person);
        Assert.True(badEdit.Succeeded, badEdit.Refusal?.Message);
        Assert.Contains(badEdit.Value!.Warnings, w =>
            w.Contains(GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal) &&
            w.Contains("GDR-1", StringComparison.Ordinal) &&
            w.Contains(missingGuid.ToString("D"), StringComparison.Ordinal));

        DraftRationale.Author(path, "bad-link", "Bad link", "Testing bad link.");
        var badFinalized = ProposalCommands.Finalize(new FinalizeRequest(path, MotifProductVersion.CurrentText, "bad-link"), TestActors.Person);
        Assert.True(badFinalized.Succeeded, badFinalized.Refusal?.Message);
        Assert.Contains(badFinalized.Value!.Warnings ?? [], w =>
            w.Contains(GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal) &&
            w.Contains("GDR-1", StringComparison.Ordinal) &&
            w.Contains(missingGuid.ToString("D"), StringComparison.Ordinal));

        // 2. Link to an object created by the same Draft passes with no warning on guide edit or finalize.
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, "created-link", "created link"), TestActors.Person).Succeeded);
        var created = ProposalCommands.ComposeIntent(new ComposeIntentRequest(
            path, MotifProductVersion.CurrentText, "created-link", "compose-author-part-of-speech",
            System.Text.Json.JsonSerializer.Serialize(new { name = "NewPos", ws = analysisWs })), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var createdGuid = CanonicalId.Parse(Assert.Single(created.Value!.Operations, op => op.EntityId is not null).EntityId!).ToGuid();
        var goodMd = baseline.Value![..end] + $"\n\nSee [NewPos](/objects/{createdGuid:D})." + baseline.Value![end..];
        var goodEdit = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", goodMd, "created-link"), TestActors.Person);
        Assert.True(goodEdit.Succeeded, goodEdit.Refusal?.Message);
        Assert.DoesNotContain(goodEdit.Value!.Warnings, w => w.Contains(GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal));

        DraftRationale.Author(path, "created-link", "Created link", "Testing created link.");
        var goodFinalized = ProposalCommands.Finalize(new FinalizeRequest(path, MotifProductVersion.CurrentText, "created-link"), TestActors.Person);
        Assert.True(goodFinalized.Succeeded, goodFinalized.Refusal?.Message);
        Assert.DoesNotContain(goodFinalized.Value!.Warnings ?? [], w => w.Contains(GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal));

        // 3. Link to an object deleted by the same Draft warns on guide edit and finalize.
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, "deleted-link", "deleted link"), TestActors.Person).Succeeded);
        var ruleMd = baseline.Value![..end] + $"\n\nSee [raise](/objects/{doomedRule:D})." + baseline.Value![end..];
        var deletedLinkEdit = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", ruleMd, "deleted-link"), TestActors.Person);
        Assert.True(deletedLinkEdit.Succeeded, deletedLinkEdit.Refusal?.Message);
        // Before delete is staged, no warning.
        Assert.DoesNotContain(deletedLinkEdit.Value!.Warnings, w => w.Contains(GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal));

        var deleted = ProposalCommands.ComposeIntent(new ComposeIntentRequest(
            path, MotifProductVersion.CurrentText, "deleted-link", "compose-delete-phonological-rule",
            System.Text.Json.JsonSerializer.Serialize(new { target = CanonicalId.FromGuid(doomedRule).Value, expectedName = "raise" })), TestActors.Person);
        Assert.True(deleted.Succeeded, deleted.Refusal?.Message);

        // Editing again now that delete is in the Draft warns immediately.
        var reEdit = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1",
            AsOf(path, "GDR-1", "deleted-link").Replace("See [raise]", "Check [raise]", StringComparison.Ordinal), "deleted-link"), TestActors.Person);
        Assert.True(reEdit.Succeeded, reEdit.Refusal?.Message);
        Assert.Contains(reEdit.Value!.Warnings, w =>
            w.Contains(GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal) &&
            w.Contains("GDR-1", StringComparison.Ordinal) &&
            w.Contains(doomedRule.ToString("D"), StringComparison.Ordinal));

        DraftRationale.Author(path, "deleted-link", "Deleted link", "Testing deleted link.");
        var deletedFinalized = ProposalCommands.Finalize(new FinalizeRequest(path, MotifProductVersion.CurrentText, "deleted-link"), TestActors.Person);
        Assert.True(deletedFinalized.Succeeded, deletedFinalized.Refusal?.Message);
        Assert.Contains(deletedFinalized.Value!.Warnings ?? [], w =>
            w.Contains(GdrSyncCodes.CitesMissingObject, StringComparison.Ordinal) &&
            w.Contains("GDR-1", StringComparison.Ordinal) &&
            w.Contains(doomedRule.ToString("D"), StringComparison.Ordinal));
    }

    [Fact]
    public void AnEscapedBulletPhonemeInTheFramePassesGuideEditShowAndCheck()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var ws = cache.DefaultAnalWs;
                var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phoneme);
                phoneme.Name.set_String(ws, "-");
                var code = services.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(code);
                code.Representation.set_String(ws, "-");

                var list = services.GetInstance<ICmPossibilityListFactory>().CreateUnowned(GdrReader.ListName, ws);
                var sounds = services.GetInstance<ICmPossibilityFactory>().Create();
                list.PossibilitiesOS.Add(sounds);
                sounds.Abbreviation.set_String(ws, "GDR-1");
                sounds.Name.set_String(ws, "Sounds and spelling");
                var frame = services.GetInstance<ICmPossibilityFactory>().Create();
                list.PossibilitiesOS.Add(frame);
                frame.Abbreviation.set_String(ws, "GDR-2");
                frame.Name.set_String(ws, "Frame");
            });
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

        var nested = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", "- - (phoneme)"), TestActors.Person);
        Assert.False(nested.Succeeded);
        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, nested.Refusal!.Code);

        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", "- \\- (phoneme)\n- SeededNoun (word class)"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var recaptured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(recaptured.Succeeded, recaptured.Refusal?.Message);

        var stored = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2"));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        Assert.Equal(2, stored.Value!.Discussion.Count);
        var paragraph = stored.Value.Discussion[0];
        Assert.Equal("Bulleted List", paragraph.Style);
        Assert.Equal("- (phoneme)", string.Concat(paragraph.Runs.Select(run => run.Text)));

        var shown = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-2"),
            Path.GetFileNameWithoutExtension(path), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Contains(@"\- (phoneme)", shown.Value, StringComparison.Ordinal);

        var roundTrip = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", shown.Value!), TestActors.Person);
        Assert.True(roundTrip.Succeeded, roundTrip.Refusal?.Message);
        Assert.Equal(0, roundTrip.Value!.OperationCount);
        Assert.Empty(roundTrip.Value.Fields);

        var checkedResult = GdrQuery.Check(new GdrCheckRequest(path, RunBlocks: false), TestActors.Person);
        Assert.True(checkedResult.Succeeded, checkedResult.Refusal?.Message);
        Assert.True(checkedResult.Value!.InSync,
            string.Join("; ", checkedResult.Value.Findings.Select(f => $"{f.Code}: {f.Message}")));
        Assert.Empty(checkedResult.Value.Findings);
    }

    private string ProjectWithGdrs(Action<LcmCache>? alsoSeed = null)
    {
        if (alsoSeed is null) return shared.RestorePlain(pristine);
        if (alsoSeed == HeadingStyles) return shared.RestoreHeadings(pristine);
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededGdrs.Seed(cache);
            alsoSeed(cache);
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        return path;
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "gdr-edit-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
