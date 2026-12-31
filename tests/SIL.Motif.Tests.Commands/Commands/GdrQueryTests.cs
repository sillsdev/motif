using System.Text.Json.Nodes;
using System.Security.Cryptography;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrQueryTests(PristineProjectFixture pristine, GdrQueryTests.SharedGdrFixture shared)
    : IClassFixture<GdrQueryTests.SharedGdrFixture>, IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.Tests.GdrQuery", Guid.NewGuid().ToString("N"));

    /// <summary>Read-only GDR baseline fixtures built once per class, plus a restorable snapshot for mutating tests.</summary>
    public sealed class SharedGdrFixture : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string _root = MachineScope.UniqueScratch("motif-gdr-query-shared-");
        private string? _baselinePath;
        private string? _baselineWorkDir;
        private string? _baselineSnapshotDir;
        private string? _noBaselinePath;
        private string? _linksPath;
        private string? _secondGuidePath;
        private string? _linksWorkDir;
        private string? _linksSnapshotDir;
        private LcmCache? _seededCache;

        public SharedGdrFixture(PristineProjectFixture pristine) => _pristine = pristine;

        public string BaselinePath => _baselinePath ??= Build("baseline", captureBaseline: true);
        public string NoBaselinePath => _noBaselinePath ??= Build("nobaseline", captureBaseline: false);
        public string LinksPath => _linksPath ??= Build("links", captureBaseline: true, SeededGdrs.SeedLinks);
        public string SecondGuidePath => _secondGuidePath ??= Build("second-guide", captureBaseline: true, SeededGdrs.SeedSecondGuideWithRows);

        public LcmCache SeededCache
        {
            get
            {
                if (_seededCache is null)
                {
                    var path = BaselinePath;
                    _seededCache = new FwDataProjectLoader().LoadCache(path);
                }
                return _seededCache;
            }
        }

        public string RestoreMutableBaseline()
        {
            if (_baselineSnapshotDir is null)
            {
                _baselineSnapshotDir = Path.Combine(_root, "mutable-baseline-snapshot");
                _baselineWorkDir = Path.Combine(_root, "mutable-baseline-work");
                var path = BuildInto(_baselineWorkDir, captureBaseline: true);
                CopyDirectory(_baselineWorkDir, _baselineSnapshotDir);
                return path;
            }
            if (Directory.Exists(_baselineWorkDir!)) Directory.Delete(_baselineWorkDir!, true);
            CopyDirectory(_baselineSnapshotDir, _baselineWorkDir!);
            return Path.Combine(_baselineWorkDir!, NewLangProjFixture.ProjectName + ".fwdata");
        }

        public string RestoreMutableLinks()
        {
            if (_linksSnapshotDir is null)
            {
                _linksSnapshotDir = Path.Combine(_root, "mutable-links-snapshot");
                _linksWorkDir = Path.Combine(_root, "mutable-links-work");
                var path = BuildInto(_linksWorkDir, captureBaseline: true, SeededGdrs.SeedLinks);
                CopyDirectory(_linksWorkDir, _linksSnapshotDir);
                return path;
            }
            if (Directory.Exists(_linksWorkDir!)) Directory.Delete(_linksWorkDir!, true);
            CopyDirectory(_linksSnapshotDir, _linksWorkDir!);
            return Path.Combine(_linksWorkDir!, NewLangProjFixture.ProjectName + ".fwdata");
        }

        private string Build(string name, bool captureBaseline, Action<LcmCache>? extra = null)
        {
            var dir = Path.Combine(_root, name);
            return BuildInto(dir, captureBaseline, extra);
        }

        private string BuildInto(string dir, bool captureBaseline, Action<LcmCache>? extra = null)
        {
            Directory.CreateDirectory(dir);
            var projectPath = Path.Combine(dir, NewLangProjFixture.ProjectName + ".fwdata");
            using (var scratch = _pristine.NewScratch())
            {
                SeededGdrs.Seed(scratch);
                extra?.Invoke(scratch);
                new FwDataProjectLoader().SavePrivate(scratch);
                PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(scratch.ProjectId.Path)!, dir);
            }
            if (captureBaseline)
            {
                var baselineRoot = Path.Combine(dir, "baseline-root");
                Directory.CreateDirectory(baselineRoot);
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), baselineRoot).Succeeded);
                using var database = ProjectMotifDatabase.Open(projectPath);
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                command.ExecuteNonQuery();
            }
            return projectPath;
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            foreach (var dir in Directory.EnumerateDirectories(source))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }

        public void Dispose()
        {
            _seededCache?.Dispose();
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void CheckWithNoBaselineSaysSoAndCheckReadsTheBaselineWhenThereIsOne()
    {
        var none = GdrQuery.Check(new GdrCheckRequest(shared.NoBaselinePath), TestActors.Person);
        Assert.True(none.Succeeded, none.Refusal?.Message);
        Assert.False(none.Value!.HasBaseline);

        var path = shared.BaselinePath;
        var checkedGdrs = GdrQuery.Check(new GdrCheckRequest(path), TestActors.Person);

        Assert.True(checkedGdrs.Succeeded, checkedGdrs.Refusal?.Message);
        var value = checkedGdrs.Value!;
        Assert.True(value.HasBaseline);
        Assert.NotNull(value.Baseline);
        Assert.Equal(4, value.Counts.Records);
        Assert.NotNull(value.Timing);
        Assert.Equal([GdrSyncCodes.SoundsPartNotFirst, GdrSyncCodes.FrameMissing], value.Findings.Select(finding => finding.Code));
        Assert.True(value.InSync);
    }

    [Fact]
    public void CheckWithNoBaselineIsNotMeasuredAndNeverInSync()
    {
        var check = GdrQuery.Check(new GdrCheckRequest(shared.NoBaselinePath), TestActors.Person).Value!;

        var json = JsonNode.Parse(ProjectionJson.Serialize(check))!.AsObject();
        Assert.Equal("not-measured", (string?)json["state"]);
        Assert.True(json.ContainsKey("inSync"));
        Assert.Null(json["inSync"]);
        Assert.Contains("motif baseline capture", Assert.Single(check.NotMeasured).Command, StringComparison.Ordinal);
    }

    [Fact]
    public void AtWorksWithOrWithoutClaimsAndNamesBaselineOrAProposal()
    {
        var path = shared.BaselinePath;

        var atBaselineNoClaims = GdrQuery.Check(new GdrCheckRequest(path, At: "baseline", RunBlocks: false), TestActors.Person);
        Assert.True(atBaselineNoClaims.Succeeded, atBaselineNoClaims.Refusal?.Message);
        Assert.Equal("baseline", atBaselineNoClaims.Value!.At);
        Assert.Equal("grammar-read.invalid-request", GdrQuery.Check(new GdrCheckRequest(path, At: ""), TestActors.Person).Refusal!.Code);
        Assert.Equal("grammar-read.invalid-request", GdrQuery.Check(new GdrCheckRequest(path, At: "next-week"), TestActors.Person).Refusal!.Code);
        Assert.Equal("grammar-read.invalid-request", GdrQuery.Check(new GdrCheckRequest(path, Claims: true, At: ""), TestActors.Person).Refusal!.Code);
        Assert.Equal("grammar-read.invalid-request", GdrQuery.Check(new GdrCheckRequest(path, Claims: true, At: "next-week"), TestActors.Person).Refusal!.Code);
        var noTrial = GdrQuery.Check(new GdrCheckRequest(path, Claims: true, At: CanonicalId.FromGuid(Guid.NewGuid()).Value), TestActors.Person);
        Assert.False(noTrial.Succeeded);
        Assert.NotEqual("trial.none", noTrial.Refusal!.Code);

        var atBaseline = GdrQuery.Check(new GdrCheckRequest(path, Claims: true, At: "baseline"), TestActors.Person);
        Assert.True(atBaseline.Succeeded, atBaseline.Refusal?.Message);
        Assert.Equal("baseline", atBaseline.Value!.At);
        Assert.Null(GdrQuery.Check(new GdrCheckRequest(path, Claims: true), TestActors.Person).Value!.At);
    }

    [Fact]
    public void CheckAtGuideOnlyProposalWithoutClaimsCatchesInterlinearMisalignedBeforeApply()
    {
        var path = ProjectWithGdrs(captureBaseline: true);

        var baselineCheck = GdrQuery.Check(new GdrCheckRequest(path, RunBlocks: false), TestActors.Person);
        Assert.True(baselineCheck.Succeeded, baselineCheck.Refusal?.Message);
        Assert.DoesNotContain(baselineCheck.Value!.Findings, finding => finding.Code == GdrSyncCodes.InterlinearMisaligned);

        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, "guide-interlinear", "Add interlinear example", null), TestActors.Person).Succeeded);
        var markdown = "word: ki tabu\n\nmorphemes: ki tabu\n\ngloss: ki-tabu";
        var staged = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", markdown, "guide-interlinear"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        var draftProposal = ProposalCommands.Show(
            new ShowProposalRequest(path, MotifProductVersion.CurrentText, "guide-interlinear"), TestActors.Person);
        Assert.True(draftProposal.Succeeded, draftProposal.Refusal?.Message);

        var atDraft = GdrQuery.Check(new GdrCheckRequest(path, At: draftProposal.Value!.ProposalId, RunBlocks: false), TestActors.Person);
        Assert.True(atDraft.Succeeded, atDraft.Refusal?.Message);
        Assert.Null(atDraft.Value!.Claims);
        Assert.Contains(draftProposal.Value.ProposalId, atDraft.Value.At, StringComparison.Ordinal);
        Assert.Contains(atDraft.Value.Findings, finding => finding.Code == GdrSyncCodes.InterlinearMisaligned);

        var black = ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(path, MotifProductVersion.CurrentText,
            "guide-interlinear", NotApplicable: "guide", Reason: "Guide-only edit"), TestActors.Person);
        Assert.True(black.Succeeded, black.Refusal?.Message);
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(path, MotifProductVersion.CurrentText,
            draftProposal.Value.ProposalId, "Add interlinear example.")).Succeeded);
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, MotifProductVersion.CurrentText, "guide-interlinear"), TestActors.Person);
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        var atFinalized = GdrQuery.Check(new GdrCheckRequest(path, At: finalized.Value!.ProposalId, RunBlocks: false), TestActors.Person);
        Assert.True(atFinalized.Succeeded, atFinalized.Refusal?.Message);
        Assert.Null(atFinalized.Value!.Claims);
        Assert.Contains(finalized.Value.ProposalId, atFinalized.Value.At, StringComparison.Ordinal);
        Assert.Contains(atFinalized.Value.Findings, finding => finding.Code == GdrSyncCodes.InterlinearMisaligned);
    }

    [Fact]
    public void ListNamesEachRecordByNumberTitleAndAbstract()
    {
        var path = shared.BaselinePath;

        var listed = GdrQuery.ListWhole(new GdrListRequest(path));

        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        Assert.True(listed.Value!.HasBaseline);
        Assert.NotNull(listed.Value.Baseline);
        Assert.Collection(listed.Value.Records,
            first =>
            {
                Assert.Equal("GDR-1", first.Abbreviation);
                Assert.Equal("title-1", first.Title);
                Assert.Equal("abstract-1", first.Description);
                Assert.Null(first.ParentId);
            },
            nested =>
            {
                Assert.Equal("GDR-1a", nested.Abbreviation);
                Assert.Equal(listed.Value.Records[0].Id, nested.ParentId);
            },
            second => Assert.Equal("GDR-2", second.Abbreviation),
            third =>
            {
                Assert.Equal("", third.Abbreviation);
                Assert.Equal("title-3", third.Title);
                Assert.Equal("", third.Description);
            });
    }

    [Fact]
    public void ShowReadsTheTitleAndDescriptionAsWritingSystemAlternatives()
    {
        var shown = GdrReader.Show(shared.SeededCache, "GDR-1")!;

        Assert.Contains(shown.TitleAlternatives, item => item.WritingSystem == "en" && item.Text == "title-1");
        Assert.Contains(shown.DescriptionAlternatives, item => item.WritingSystem == "en" && item.Text == "abstract-1");
    }

    [Fact]
    public void WholeRecordEditsStageTogetherAndARefusalKeepsTheDraftUnchanged()
    {
        var path = shared.RestoreMutableBaseline();
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        var title = shown.TitleAlternatives.Single(item => item.WritingSystem == "en");
        var description = shown.DescriptionAlternatives.Single(item => item.WritingSystem == "en");
        TextRichStringPayload Edit(string field, RichStringAlternative began, string text) =>
            new(field, "en", [new TextRun(text, "en")], new(began.Text, began.Digest));
        var name = Edit("CmPossibility.Name", title, "new title");
        var abstractEdit = Edit("CmPossibility.Description", description, "new abstract");

        var staged = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id, [name, abstractEdit], null), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(2, staged.Value![^1].OperationCount);
        var invalid = abstractEdit with { Runs = [new TextRun("bad", "en", "No Such Style")] };
        var refused = ProposalCommands.StageGdrMarkdown(path, new(shown.Record.Id, [name with { Runs = [new TextRun("other", "en")] }, invalid], null), TestActors.Person);
        Assert.False(refused.Succeeded);
        var pending = ProposalCommands.PendingGdrTitle(new TextRichStringFieldRequest(path, shown.Record.Id, "CmPossibility.Name", "en"));
        Assert.Equal("new title", pending.Value!.RichString!.Text);
    }

    [Fact]
    public void ShowOpensASubItemByNumberAndById()
    {
        var path = shared.BaselinePath;
        var nested = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records[1];

        var byNumber = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1a"));
        var byId = GdrQuery.ShowWhole(new GdrShowRequest(path, nested.Id));

        Assert.True(byNumber.Succeeded, byNumber.Refusal?.Message);
        Assert.True(byId.Succeeded, byId.Refusal?.Message);
        Assert.Equal(nested.ParentId, byNumber.Value!.Record.ParentId);
        Assert.Equal("z", Assert.Single(Assert.Single(byId.Value!.Discussion).Runs).Text);
    }

    [Fact]
    public void ARecordWithoutAnAbbreviationIsNeverOpenedByAPlaceholder()
    {
        var path = shared.BaselinePath;
        var untitled = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records[3];

        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.ShowWhole(new GdrShowRequest(path, "***")).Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.ShowWhole(new GdrShowRequest(path, "-")).Refusal!.Code);
        Assert.Equal("title-3", GdrQuery.ShowWhole(new GdrShowRequest(path, untitled.Id)).Value!.Record.Title);
    }

    [Fact]
    public void ShowResolvesEverySpellingOfALinkToItsTargetAndMarksAMissingTargetBroken()
    {
        var path = shared.LinksPath;

        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, SeededGdrs.LinksRecord));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var targets = shown.Value!.Discussion.Select(paragraph => paragraph.Runs.Single().Target).ToArray();
        Assert.Equal(6, targets.Length);
        Assert.All(targets.Take(5), target => Assert.Equal(new GdrLinkTarget(GdrLinkState.Resolved, "Lexical entry", "entry-1", "gloss-1"), target));
        Assert.Equal(new GdrLinkTarget(GdrLinkState.Broken, null, null, ""), targets[5]);
    }

    [Fact]
    public void ShowSaysAnExternalHyperlinkIsExternalAndLeavesAnObjectRunWithoutATarget()
    {
        var path = shared.BaselinePath;

        var runs = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!.Discussion[0].Runs;

        Assert.Equal(new GdrLinkTarget(GdrLinkState.External, null, "https://example.invalid/x", ""), runs.Single(run => run.Text == "link").Target);
        Assert.Null(runs.Single(run => run.Text == "￼").Target);
        Assert.All(runs.Where(run => run.Text is "x" or "y"), run => Assert.Null(run.Target));
    }

    [Fact]
    public void ShowKeepsALinkTargetAndAnObjectRunsData()
    {
        var path = shared.BaselinePath;

        var runs = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!.Discussion[0].Runs;

        Assert.Equal(SeededGdrs.HyperlinkData, runs.Single(run => run.Text == "link").ObjData);
        var embedded = runs.Single(run => run.Text == "￼");
        Assert.Equal(SeededGdrs.ObjectData, embedded.ObjData);
        Assert.All(runs.Where(run => run.Text is "x" or "y"), run => Assert.Null(run.ObjData));
    }

    [Fact]
    public void AStyleCycleIsARefusalNotAnInvalidOperation()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        SeededGdrs.SeedStyleCycle(cache);

        var refused = Assert.Throws<GdrRefusalException>(() => GdrReader.Show(cache, "GDR-1"));

        Assert.Equal(RefusalCodes.GdrStyleCycle, refused.Refusal.Code);
        Assert.Contains("Loop A", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Loop B", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CapturingAProjectWithCyclicStylesSucceedsAndGuideShowNamesTheLoop()
    {
        var dir = Path.Combine(_root, "style-cycle-capture");
        Directory.CreateDirectory(dir);
        using (var cache = pristine.NewScratch())
        {
            SeededGdrs.Seed(cache);
            SeededGdrs.SeedStyleCycle(cache);
            new FwDataProjectLoader().SavePrivate(cache);
            PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(cache.ProjectId.Path)!, dir);
        }
        var project = Path.Combine(dir, NewLangProjFixture.ProjectName + ".fwdata");
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project, NoBackground: true), Path.Combine(_root, "managed"));
        Assert.True(capture.Succeeded, capture.Refusal?.Message);

        var shown = GdrQuery.ShowWhole(new GdrShowRequest(project, "GDR-1"));
        Assert.False(shown.Succeeded);
        Assert.Equal(RefusalCodes.GdrStyleCycle, shown.Refusal!.Code);
        Assert.Contains("Loop A", shown.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Loop B", shown.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoListsWithTheRecordsNameAreBothReadAndTheListWarnsWithTheSecondListsGuide()
    {
        var path = shared.SecondGuidePath;

        var list = GdrQuery.ListWhole(new GdrListRequest(path)).Value!;
        Assert.Contains(list.Records, record => record.Title == "from-clone-b");
        Assert.Contains(list.Records, record => record.Title == "title-1");
        Assert.Contains(list.Warnings, warning => warning.Contains("A second Grammar Guide list", StringComparison.Ordinal) &&
            warning.Contains("move the items", StringComparison.Ordinal));
        Assert.Equal("title-1", GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!.Record.Title);
        Assert.Equal("from-clone-b", GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-9")).Value!.Record.Title);
    }

    [Fact]
    public void ASectionNumberHeldByTwoListsIsReadFromBothAndTheWarningNamesBothSections()
    {
        var path = shared.SecondGuidePath;

        var list = GdrQuery.ListWhole(new GdrListRequest(path)).Value!;
        var twos = list.Records.Where(record => record.Abbreviation == "GDR-2").ToArray();
        Assert.Equal(2, twos.Length);
        var warning = Assert.Single(list.Warnings, w => w.Contains("The section number GDR-2", StringComparison.Ordinal));
        Assert.All(twos, record => Assert.Contains(record.Id, warning, StringComparison.Ordinal));
    }

    [Fact]
    public void ASecondListNamedByTheSendReceiveRepairIsReadMergedAndNamedInTheWarning()
    {
        var path = ProjectWithGdrs(captureBaseline: true, cache => SeededGdrs.SeedSecondGuideNamed(cache, "Grammar Guide1"));

        var list = GdrQuery.ListWhole(new GdrListRequest(path)).Value!;
        Assert.Contains(list.Records, record => record.Title == "from-clone-b");
        Assert.Contains(list.Warnings, warning => warning.Contains("'Grammar Guide1'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Grammar Guidebook")]
    [InlineData("Grammar Guide 2")]
    [InlineData("grammar guide1")]
    public void AListWhoseNameTheRepairDoesNotProduceIsNotTheGuide(string name)
    {
        var path = ProjectWithGdrs(captureBaseline: true, cache => SeededGdrs.SeedSecondGuideNamed(cache, name));

        var list = GdrQuery.ListWhole(new GdrListRequest(path)).Value!;
        Assert.DoesNotContain(list.Records, record => record.Title == "from-clone-b");
        Assert.Empty(list.Warnings);
    }

    [Fact]
    public void OneGuideListRaisesNoWarning()
    {
        var path = shared.BaselinePath;

        Assert.Empty(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Warnings);
    }

    [Fact]
    public void AListStillNamedGrammarDesignRecordsIsReadAndTheGuideCheckSaysToRenameIt()
    {
        var path = ProjectWithGdrs(captureBaseline: true, SeededGdrs.SeedOldListName);

        Assert.NotEmpty(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records);
        Assert.True(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.UsesOldListName);
        var check = GdrQuery.Check(new GdrCheckRequest(path), TestActors.Person).Value!;
        var finding = Assert.Single(check.Findings, candidate => candidate.Code == GdrSyncCodes.ListOldName);
        Assert.Contains("Grammar Guide", finding.Message, StringComparison.Ordinal);
        Assert.Contains("Grammar Design Records", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AListNamedGrammarGuideReadsWithoutTheOldNameFinding()
    {
        var path = shared.BaselinePath;

        Assert.NotEmpty(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records);
        Assert.False(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.UsesOldListName);
        Assert.DoesNotContain(GdrQuery.Check(new GdrCheckRequest(path), TestActors.Person).Value!.Findings, finding => finding.Code == GdrSyncCodes.ListOldName);
    }

    [Fact]
    public void ListsNamedBothWaysAreBothReadAndWarned()
    {
        var path = ProjectWithGdrs(captureBaseline: true, SeededGdrs.SeedOldNamedList);

        var list = GdrQuery.ListWhole(new GdrListRequest(path)).Value!;
        Assert.NotEmpty(list.Records);
        Assert.Single(list.Warnings);
        Assert.Equal("title-1", GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!.Record.Title);
    }

    [Fact]
    public void TwoRecordsWithOneAbbreviationRefuseShowByThatNumberButNotById()
    {
        var path = ProjectWithGdrs(captureBaseline: true, SeededGdrs.SeedDuplicateAbbreviation);

        Assert.Equal(RefusalCodes.GdrAmbiguous, GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2")).Refusal!.Code);
        var id = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Single(record => record.Title == "title-4").Id;
        Assert.Equal("title-4", GdrQuery.ShowWhole(new GdrShowRequest(path, id)).Value!.Record.Title);
    }

    [Fact]
    public void ShowGivesTheDiscussionAsRunsWithTheStylesAndWritingSystemsItUses()
    {
        var path = shared.BaselinePath;

        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "gdr-1"));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var response = shown.Value!;
        Assert.Equal("GDR-1", response.Record.Abbreviation);
        Assert.Equal(2, response.Discussion.Count);

        var first = response.Discussion[0];
        Assert.False(first.RightToLeft);
        Assert.Equal("Normal", first.Style);
        Assert.Equal("x", first.Runs[0].Text);
        Assert.Equal("y", first.Runs.Single(run => run.Style == "Emphasis").Text);

        var second = response.Discussion[1];
        Assert.True(second.RightToLeft);
        Assert.Equal(SeededProject.RightToLeftTag, second.Runs[0].WritingSystem);
        Assert.Equal("ar-text", second.Runs[0].Text);

        var characterStyle = response.Styles.Single(style => style.Name == "Emphasis");
        Assert.Equal(GdrStyleKind.Character, characterStyle.Kind);
        Assert.Equal(1, characterStyle.ByWritingSystem[response.DefaultAnalysis].Ints[TextPropertyNumbers.Italic].Value);
        Assert.Equal(GdrStyleKind.Paragraph, response.Styles.Single(style => style.Name == "Normal").Kind);

        Assert.Equal("rtl", response.WritingSystems.Single(system => system.Tag == SeededProject.RightToLeftTag).Direction);
        Assert.Equal("ltr", response.WritingSystems.Single(system => system.Tag == response.DefaultAnalysis).Direction);
        Assert.NotNull(response.Baseline);
    }

    [Fact]
    public void ShowOffersEveryStyleAndWritingSystemOfTheProjectEvenWhenTheDiscussionUsesNone()
    {
        var path = shared.BaselinePath;

        var response = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1a")).Value!;

        Assert.Equal(GdrStyleKind.Character, response.Styles.Single(style => style.Name == SeededGdrs.StrongStyle).Kind);
        Assert.Equal(GdrStyleKind.Character, response.Styles.Single(style => style.Name == "Emphasis").Kind);
        Assert.Equal(GdrStyleKind.Paragraph, response.Styles.Single(style => style.Name == SeededGdrs.QuoteStyle).Kind);
        var strong = response.Styles.Single(style => style.Name == SeededGdrs.StrongStyle);
        Assert.Equal(1, strong.ByWritingSystem[SeededProject.RightToLeftTag].Ints[TextPropertyNumbers.Bold].Value);
        Assert.Equal("rtl", response.WritingSystems.Single(system => system.Tag == SeededProject.RightToLeftTag).Direction);
        Assert.Contains(response.WritingSystems, system => system.Tag == response.DefaultVernacular);
    }

    [Fact]
    public void ACallerCannotPoisonCachedStyleProperties()
    {
        var catalogs = new GdrStyleCatalogCache();
        var path = shared.BaselinePath;
        var first = GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), catalogs).Value!;
        var properties = first.Styles.Single(style => style.Name == "Emphasis").ByWritingSystem[first.DefaultAnalysis];
        var integers = Assert.IsAssignableFrom<IDictionary<int, GdrIntProperty>>(properties.Ints);
        var strings = Assert.IsAssignableFrom<IDictionary<int, string>>(properties.Strings);
        var original = integers[TextPropertyNumbers.Italic];
        var originalStrings = strings.ToDictionary(pair => pair.Key, pair => pair.Value);

        Assert.Throws<NotSupportedException>(() => integers[TextPropertyNumbers.Italic] = new GdrIntProperty(0, 0));
        Assert.Throws<NotSupportedException>(() => strings[TextPropertyNumbers.FontFamily] = "Caller font");

        var second = GdrQuery.Show(new GdrShowRequest(path, "GDR-2"), catalogs).Value!;
        var cached = second.Styles.Single(style => style.Name == "Emphasis").ByWritingSystem[second.DefaultAnalysis];
        Assert.Same(first.Styles, second.Styles);
        Assert.Equal(original, cached.Ints[TextPropertyNumbers.Italic]);
        Assert.Equal(originalStrings.OrderBy(pair => pair.Key), cached.Strings.OrderBy(pair => pair.Key));
    }

    [Fact]
    public void RepeatedRecordClicksResolveStylesOncePerBaseline()
    {
        var catalogs = new GdrStyleCatalogCache();
        var path = shared.BaselinePath;
        var first = GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), catalogs).Value!;
        var second = GdrQuery.Show(new GdrShowRequest(path, "GDR-1a"), catalogs).Value!;
        var third = GdrQuery.Show(new GdrShowRequest(path, "GDR-2"), catalogs).Value!;
        var baseline = ReadBaseline(path);

        Assert.Equal(1, catalogs.For(baseline.FwDataPath, baseline.Token).ResolutionPasses);
        Assert.Same(first.Styles, second.Styles);
        Assert.Same(first.Styles, third.Styles);
        Assert.NotEmpty(first.Discussion);
        Assert.Empty(third.Discussion);
    }

    [Fact]
    public void RecordOnlyWritingSystemsAreCachedWithoutChangingOtherRecordsInventories()
    {
        var catalogs = new GdrStyleCatalogCache();
        var path = ProjectWithGdrs(captureBaseline: true, cache =>
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.ServiceLocator.WritingSystemManager.GetOrSet("de", out var german);
                SeededGdrs.Records(cache).PossibilitiesOS[1].Name.set_String(german.Handle,
                    TsStringUtils.MakeString("Titel", german.Handle));
            }));
        var first = GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), catalogs).Value!;
        var extra = GdrQuery.Show(new GdrShowRequest(path, "GDR-2"), catalogs).Value!;
        var firstAgain = GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), catalogs).Value!;
        var extraAgain = GdrQuery.Show(new GdrShowRequest(path, "GDR-2"), catalogs).Value!;
        var baseline = ReadBaseline(path);

        Assert.Equal(2, catalogs.For(baseline.FwDataPath, baseline.Token).ResolutionPasses);
        Assert.DoesNotContain(firstAgain.WritingSystems, ws => ws.Tag == "de");
        Assert.Contains(extra.WritingSystems, ws => ws.Tag == "de");
        Assert.All(extra.Styles, style => Assert.True(style.ByWritingSystem.ContainsKey("de")));
        Assert.Same(first.Styles, firstAgain.Styles);
        Assert.Same(extra.Styles, extraAgain.Styles);
    }

    [Fact]
    public void ANewBaselineRefreshesStylesAndWritingSystemsAndProjectsNeverShareThem()
    {
        var catalogs = new GdrStyleCatalogCache();
        var path = shared.RestoreMutableBaseline();
        var before = GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), catalogs).Value!;
        var oldBaseline = ReadBaseline(path);
        var oldCatalog = catalogs.For(oldBaseline.FwDataPath, oldBaseline.Token);
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var emphasis = cache.LangProject.StylesOC.Single(style => style.Name == "Emphasis");
                var rules = TsStringUtils.MakePropsBldr();
                rules.SetIntPropValues((int)FwTextPropType.ktptItalic, (int)FwTextPropVar.ktpvEnum, 0);
                emphasis.Rules = rules.GetTextProps();
                cache.ServiceLocator.WritingSystemManager.GetOrSet("de", out var german);
                cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Add(german);
                cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Add(german);
            });
            new FwDataProjectLoader().Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path),
            Path.Combine(_root, Guid.NewGuid().ToString("N"))).Succeeded);

        var after = GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), catalogs).Value!;
        var current = ReadBaseline(path);
        var newCatalog = catalogs.For(current.FwDataPath, current.Token);
        Assert.NotEqual(before.Baseline, after.Baseline);
        Assert.NotSame(oldCatalog, newCatalog);
        Assert.Equal(1, oldCatalog.ResolutionPasses);
        Assert.Equal(1, newCatalog.ResolutionPasses);
        Assert.Equal(1, before.Styles.Single(style => style.Name == "Emphasis")
            .ByWritingSystem[before.DefaultAnalysis].Ints[TextPropertyNumbers.Italic].Value);
        Assert.Equal(0, after.Styles.Single(style => style.Name == "Emphasis")
            .ByWritingSystem[after.DefaultAnalysis].Ints[TextPropertyNumbers.Italic].Value);
        Assert.DoesNotContain(before.WritingSystems, ws => ws.Tag == "de");
        Assert.Contains(after.WritingSystems, ws => ws.Tag == "de");
        Assert.Contains(after.Styles, style => style.ByWritingSystem.ContainsKey("de"));

        var otherPath = shared.LinksPath;
        var other = GdrQuery.Show(new GdrShowRequest(otherPath, "GDR-1"), catalogs).Value!;
        Assert.NotSame(after.Styles, other.Styles);
        Assert.DoesNotContain(other.WritingSystems, ws => ws.Tag == "de");
        var again = GdrQuery.Show(new GdrShowRequest(path, "GDR-2"), catalogs).Value!;
        Assert.Contains(again.WritingSystems, ws => ws.Tag == "de");
    }

    [Fact]
    public async Task ParallelRecordClicksResolveStylesOnce()
    {
        var catalogs = new GdrStyleCatalogCache();
        var path = shared.BaselinePath;
        using var start = new Barrier(4);
        var reads = Enumerable.Range(0, 4).Select(index => Task.Run(() =>
        {
            start.SignalAndWait();
            return GdrQuery.Show(new GdrShowRequest(path, index % 2 == 0 ? "GDR-1" : "GDR-2"), catalogs);
        })).ToArray();
        var responses = await Task.WhenAll(reads);
        Assert.All(responses, response => Assert.True(response.Succeeded, response.Refusal?.Message));
        Assert.All(responses, response => Assert.Same(responses[0].Value!.Styles, response.Value!.Styles));
        var baseline = ReadBaseline(path);
        Assert.Equal(1, catalogs.For(baseline.FwDataPath, baseline.Token).ResolutionPasses);
    }

    [Fact]
    public void ShowAcceptsTheCanonicalIdAsWellAsTheNumber()
    {
        var path = shared.BaselinePath;
        var id = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records[2].Id;

        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal("GDR-2", shown.Value!.Record.Abbreviation);
        Assert.Empty(shown.Value.Discussion);
    }

    [Fact]
    public void ShowRefusesAnUnknownRecordAndAnEmptyId()
    {
        var path = shared.BaselinePath;

        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-99")).Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrEmptyId, GdrQuery.ShowWhole(new GdrShowRequest(path, " ")).Refusal!.Code);
    }

    [Fact]
    public void WithoutABaselineTheListIsEmptyAndShowRefuses()
    {
        var path = shared.NoBaselinePath;

        var listed = GdrQuery.ListWhole(new GdrListRequest(path));

        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        Assert.False(listed.Value!.HasBaseline);
        Assert.Empty(listed.Value.Records);
        Assert.Contains("motif baseline capture", (string?)JsonNode.Parse(ProjectionJson.Serialize(listed.Value))!["reason"], StringComparison.Ordinal);
        Assert.Equal(RefusalCodes.GdrNoBaseline, GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Refusal!.Code);
    }

    [Fact]
    public void APathToAnEntryLinksToItInLexiconEditNamingTheProject()
    {
        var path = shared.LinksPath;

        var linked = GdrQuery.LinkToPath(new GdrLinkToPathRequest(path, "/lexicon/entry-1"));

        Assert.True(linked.Succeeded, linked.Refusal?.Message);
        Assert.Equal("Lexical entry", linked.Value!.Kind);
        Assert.Equal("entry-1", linked.Value.Name);
        Assert.Equal("gloss-1", linked.Value.Description);
        Assert.Equal("lexiconEdit", FieldWorksLinks.ToolOf(linked.Value.ObjData[1..]));
        Assert.Contains("database%3d" + Path.GetFileNameWithoutExtension(path), linked.Value.ObjData, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void APathToAnItemOfACustomListLinksToItInTheListsTool()
    {
        var item = "";
        var path = ProjectWithGdrs(captureBaseline: true, cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().CreateUnowned("list 1", cache.DefaultAnalWs);
            var possibility = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(possibility);
            possibility.Name.set_String(cache.DefaultAnalWs, "item-1");
            item = CanonicalId.FromGuid(possibility.Guid).Value;
        }));

        var linked = GdrQuery.LinkToPath(new GdrLinkToPathRequest(path, "/lists/list 1/item-1"));

        Assert.True(linked.Succeeded, linked.Refusal?.Message);
        Assert.Equal(item, linked.Value!.Id);
        Assert.Equal("List item", linked.Value.Kind);
        Assert.Equal("list1Edit", FieldWorksLinks.ToolOf(linked.Value.ObjData[1..]));
    }

    [Theory]
    [InlineData("/lexicon/absent-1", RefusalCodes.GdrLinkNotFound)]
    [InlineData("lexicon/entry-1", RefusalCodes.GdrLinkPathInvalid)]
    [InlineData("/lexicon/entry-1#gloss", RefusalCodes.GdrLinkPathInvalid)]
    public void APathThatFindsNoObjectIsRefused(string written, string code)
    {
        var path = shared.LinksPath;

        Assert.Equal(code, GdrQuery.LinkToPath(new GdrLinkToPathRequest(path, written)).Refusal!.Code);
    }

    [Fact]
    public void ListAndShowSayWhenTheProjectWasSavedSinceTheBaseline()
    {
        var path = shared.RestoreMutableBaseline();
        Assert.False(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.IsStale);
        Assert.False(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!.IsStale);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        Assert.True(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.IsStale);
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1"));
        Assert.True(shown.Value!.IsStale);
        Assert.Equal("title-1", shown.Value.Record.Title);
    }

    [Fact]
    public void ListAndShowRefuseWhenTheBaselineIsNotTheOneExpected()
    {
        var path = shared.BaselinePath;
        var token = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Baseline!;
        var other = new SIL.Motif.Contract.Baselines.BaselineToken(token.ProjectIdentity, token.SemanticSnapshotDigest,
            token.ProjectionVersion, token.CapturedUtc, "sha256:" + new string('f', 64));

        Assert.True(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", token)).Succeeded);
        Assert.True(GdrQuery.ListWhole(new GdrListRequest(path, token)).Succeeded);
        Assert.Equal(RefusalCodes.GdrBaselineChanged, GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", other)).Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrBaselineChanged, GdrQuery.ListWhole(new GdrListRequest(path, other)).Refusal!.Code);
    }

    [Fact]
    public void ALinkSaysWhenTheProjectWasSavedSinceTheBaselineAndRefusesAnotherBaseline()
    {
        var path = shared.RestoreMutableLinks();
        var token = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Baseline!;
        var other = new SIL.Motif.Contract.Baselines.BaselineToken(token.ProjectIdentity, token.SemanticSnapshotDigest,
            token.ProjectionVersion, token.CapturedUtc, "sha256:" + new string('f', 64));
        var linked = GdrQuery.LinkToPath(new GdrLinkToPathRequest(path, "/lexicon/entry-1", token));
        Assert.Equal((token, false), (linked.Value!.Baseline, linked.Value.IsStale));

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        Assert.True(GdrQuery.LinkToPath(new GdrLinkToPathRequest(path, "/lexicon/entry-1")).Value!.IsStale);
        Assert.Equal(RefusalCodes.GdrBaselineChanged,
            GdrQuery.LinkToPath(new GdrLinkToPathRequest(path, "/lexicon/entry-1", other)).Refusal!.Code);
    }

    [Fact]
    public void FindsTheListUnownedAsFieldWorksStoresACustomList()
    {
        Assert.Null(SeededGdrs.Records(shared.SeededCache).Owner);
        Assert.Equal("title-1", GdrReader.List(shared.SeededCache)[0].Title);
    }

    [Theory]
    [InlineData("GDR-é", "GDR-é")]
    [InlineData("GDR-é", "GDR-é")]
    [InlineData("GDR-é", "GDR-é")]
    public void ShowMatchesAnAbbreviationWhicheverWayItsAccentsAreComposed(string stored, string typed)
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        SeededGdrs.SeedRecord(cache, stored, "title-accented");

        Assert.Equal("title-accented", GdrReader.Show(cache, typed)?.Record.Title);
    }

    [Fact]
    public void AProjectWithoutTheListHasNoRecords()
    {
        using var cache = pristine.NewScratch();

        Assert.Empty(GdrReader.List(cache));
        Assert.Null(GdrReader.Show(cache, "GDR-1"));
    }

    [Fact]
    public void ShowNamesEachParagraphByItsProjectKey()
    {
        var expected = SeededGdrs.Records(shared.SeededCache).PossibilitiesOS[0]
            .DiscussionOA.ParagraphsOS.Select(paragraph => CanonicalId.FromGuid(paragraph.Guid).Value).ToArray();

        var shown = GdrQuery.ShowWhole(new GdrShowRequest(shared.BaselinePath, "GDR-1"));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(2, expected.Length);
        Assert.Equal(expected, shown.Value!.Discussion.Select(paragraph => paragraph.Key));
    }

    [Fact]
    public void ReadingLeavesTheProjectFileUntouched()
    {
        var path = shared.BaselinePath;
        var baselineFile = BaselineFile(path);
        var before = SHA256.HashData(File.ReadAllBytes(baselineFile));

        GdrQuery.ListWhole(new GdrListRequest(path));
        GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1"));

        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(baselineFile)));
    }

    private static BaselineRecord ReadBaseline(string projectPath) => ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText,
        (database, project) => CommandOutcome<BaselineRecord>.Success(
            new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!)).Value!;

    private static string BaselineFile(string projectPath) => ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText,
        (database, project) => CommandOutcome<string>.Success(
            new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.FwDataPath)).Value!;

    private string ProjectWithGdrs(bool captureBaseline, Action<LcmCache>? extra = null)
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        extra?.Invoke(cache);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        if (captureBaseline)
        {
            var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        }
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
