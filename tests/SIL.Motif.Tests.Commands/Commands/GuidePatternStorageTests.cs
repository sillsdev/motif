using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Ambiguity patterns: Guide items with one child item per concurrent form, staged by two operations and read by query guide.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GuidePatternStorageTests(GuidePatternStorageTests.GuidePatternFixture fixture)
    : IClassFixture<GuidePatternStorageTests.GuidePatternFixture>
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    internal sealed record Seeded(string Path, string[] Msas, string Pos, string Wrong, Guid Wordform = default);

    /// <summary>Pre-built project snapshots built and restored at one stable work directory so SQLite absolute paths remain valid.</summary>
    public sealed class GuidePatternFixture : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string _root = MachineScope.UniqueScratch("motif-guide-pattern-fixture-");
        private readonly string _workDir;
        private readonly string _workFwDataPath;
        private readonly Dictionary<string, (Seeded Meta, string Snapshot)> _snapshots = new(StringComparer.Ordinal);
        private string? _fakeParserPath;

        public GuidePatternFixture(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            _workDir = Path.Combine(_root, "work");
            _workFwDataPath = Path.Combine(_workDir, NewLangProjFixture.ProjectName + ".fwdata");
        }

        internal string FakeParserPath
        {
            get
            {
                if (_fakeParserPath is not null) return _fakeParserPath;
                var path = FakeParser.Copy(Path.Combine(_root, "fake-parser"));
                FakeParser.WriteGrammarDigest(path, new string('b', 64));
                _fakeParserPath = path;
                return path;
            }
        }

        internal Seeded BlankProject() => GetOrBuild("blank", () =>
        {
            ClearWorkDir();
            return SeedInto(_workDir);
        });

        internal Seeded WithOnePattern() => GetOrBuild("one-pattern", () =>
        {
            var meta = LoadParent("blank");
            Assert.True(Add(meta).Succeeded);
            Applied(meta.Path);
            return meta;
        });

        internal Seeded WithOnePatternAndClaimEdit() => GetOrBuild("one-pattern-claim", () =>
        {
            var meta = LoadParent("one-pattern");
            StageClaimEdit(meta.Path);
            return meta;
        });

        internal Seeded WithOneAgentPattern() => GetOrBuild("agent-pattern", () =>
        {
            var meta = LoadParent("blank");
            Assert.True(AddAs(meta, TestActors.McpAs("lane-a")).Succeeded);
            Applied(meta.Path);
            return meta;
        });

        internal Seeded WithOnePosPattern() => GetOrBuild("pos-pattern", () =>
        {
            var meta = LoadParent("blank");
            Assert.True(GuidePatternCommands.Add(new GuidePatternAddRequest(meta.Path, "GDR-2",
                [meta.Msas[0] + "+" + meta.Msas[1], meta.Msas[2]], Pos: meta.Pos), TestActors.Person).Succeeded);
            Applied(meta.Path);
            return meta;
        });

        internal Seeded WithOnePatternAndStaleClaim() => GetOrBuild("one-pattern-stale-claim", () =>
        {
            var meta = LoadParent("one-pattern");
            EditGuide(meta.Path, cache => SetClaim(cache, "A changed claim."));
            Recapture(meta.Path);
            return meta;
        });

        internal Seeded WithOnePatternAndDeletedAnalysis() => GetOrBuild("one-pattern-deleted-analysis", () =>
        {
            var meta = LoadParent("one-pattern");
            EditGuide(meta.Path, cache => ((ILexEntry)cache.ServiceLocator.ObjectRepository.GetObject(CanonicalId.Parse(meta.Msas[2]).ToGuid()).Owner).Delete());
            Recapture(meta.Path);
            return meta;
        });

        internal Seeded WithOnePatternAndGloss() => GetOrBuild("one-pattern-gloss", () =>
        {
            var meta = LoadParent("blank");
            EditGuide(meta.Path, cache => SetGloss(cache, meta.Msas[2], cache.DefaultAnalWs, "first gloss", create: true));
            Recapture(meta.Path);
            Assert.True(Add(meta).Succeeded);
            Applied(meta.Path);
            return meta;
        });

        private Seeded GetOrBuild(string key, Func<Seeded> build)
        {
            if (_snapshots.TryGetValue(key, out var existing))
            {
                Restore(existing.Snapshot, _workDir, _workFwDataPath);
                return existing.Meta;
            }
            var snapshot = Path.Combine(_root, key + "-snapshot");
            var meta = build();
            SnapshotDirectoryAtomic(_workDir, _workFwDataPath, snapshot);
            _snapshots[key] = (meta, snapshot);
            return meta;
        }

        private Seeded LoadParent(string parentKey) =>
            parentKey == "blank" ? BlankProject() : WithOnePattern();

        private void ClearWorkDir()
        {
            var storePath = StorePathFor(_workFwDataPath);
            TryQuiesce(storePath);
            if (Directory.Exists(_workDir))
            {
                QuiesceDatabasesUnder(_workDir);
                Directory.Delete(_workDir, recursive: true);
            }
            TryDeleteOrphanSidecars(storePath);
            Directory.CreateDirectory(_workDir);
        }

        private Seeded SeedInto(string dir)
        {
            var msas = new List<string>();
            string pos = "", wrong = "", sourceDir;
            var wordform = Guid.Empty;
            using (var cache = _pristine.NewScratch())
            {
                SeededGdrs.Seed(cache);
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    foreach (var form in new[] { "tt", "t", "ttt", "k", "kk", "kkk" })
                    {
                        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                        var allomorph = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                        entry.LexemeFormOA = allomorph;
                        allomorph.Form.set_String(cache.DefaultVernWs, form);
                        var msa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
                        entry.MorphoSyntaxAnalysesOC.Add(msa);
                        msas.Add(CanonicalId.FromGuid(msa.Guid).Value);
                    }
                    var list = cache.LangProject.PartsOfSpeechOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                    var category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(Guid.NewGuid(), list);
                    category.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Noun", cache.DefaultAnalWs));
                    pos = CanonicalId.FromGuid(category.Guid).Value;
                    wrong = CanonicalId.FromGuid(cache.LangProject.Guid).Value;
                    wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(ParityWord, cache.DefaultVernWs)).Guid;
                });
                new FwDataProjectLoader().SavePrivate(cache);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
            }
            PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, dir);
            var path = Path.Combine(dir, NewLangProjFixture.ProjectName + ".fwdata");
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
            return new Seeded(path, [.. msas], pos, wrong, wordform);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            TryQuiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            QuiesceDatabasesUnder(sourceDir);
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectoryWithQuiesce(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                TryDeleteDirectoryWithQuiesce(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectoryWithQuiesce(stagingDir);
                throw;
            }
        }

        private static void Restore(string snapshot, string work, string workFwDataPath)
        {
            var storePath = StorePathFor(workFwDataPath);
            TryQuiesce(storePath);
            if (Directory.Exists(work))
            {
                QuiesceDatabasesUnder(work);
                Directory.Delete(work, recursive: true);
            }
            TryDeleteOrphanSidecars(storePath);
            CopyDirectory(snapshot, work);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.EnumerateDirectories(source))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
            foreach (var file in Directory.EnumerateFiles(source))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            }
        }

        private static void QuiesceDatabasesUnder(string directory)
        {
            if (!Directory.Exists(directory)) return;
            try
            {
                foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                    TryQuiesce(db);
                foreach (var db in Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories))
                    TryQuiesce(db);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryQuiesce(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryDeleteOrphanSidecars(string storePath)
        {
            try { StoreFiles.DeleteOrphanSidecars(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryDeleteDirectoryWithQuiesce(string path)
        {
            if (!Directory.Exists(path)) return;
            QuiesceDatabasesUnder(path);
            try { Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            TryDeleteDirectoryWithQuiesce(_workDir);
            TryDeleteDirectoryWithQuiesce(_root);
        }
    }

    // Restores the blank seeded snapshot (GDRs, six stem entries, category, and wordform) without booting LcmCache.
    private Seeded Project() => fixture.BlankProject();

    // Restores the snapshot that already has one applied pattern on GDR-2 (msas[0]+msas[1] vs msas[2]).
    private Seeded ProjectWithOnePattern() => fixture.WithOnePattern();

    private Seeded ProjectWithOnePatternAndClaimEdit() => fixture.WithOnePatternAndClaimEdit();

    private Seeded ProjectWithOneAgentPattern() => fixture.WithOneAgentPattern();

    private Seeded ProjectWithOnePosPattern() => fixture.WithOnePosPattern();

    private Seeded ProjectWithOnePatternAndStaleClaim() => fixture.WithOnePatternAndStaleClaim();

    private Seeded ProjectWithOnePatternAndDeletedAnalysis() => fixture.WithOnePatternAndDeletedAnalysis();

    private Seeded ProjectWithOnePatternAndGloss() => fixture.WithOnePatternAndGloss();

    private const string ParityWord = "parity-pattern";

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "pattern-root");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Applied(string path, string? draft = null)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, draft, null, TestActors.Person, null), dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
            Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
            Assert.True(applied.Value!.Applied, applied.Value.Summary);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
    }

    // Applies the pending changes and says whether they applied, with the refusal or summary text.
    private static string ApplyOutcome(string path, out bool applied)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            var outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person, null), dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
            applied = outcome.Succeeded && outcome.Value!.Applied;
            return outcome.Refusal?.Message + " " + outcome.Value?.Summary;
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static JsonObject Guide(string path, string where = "number is GDR-2", string select = "id,number,pattern-count,pattern-state,+patterns")
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "guide", At: "file:" + path, Where: where, Select: select), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!.AsObject();
    }

    private static JsonArray PatternsOf(string path) => Guide(path)["rows"]!.AsArray().Single()!["patterns"]!.AsArray();

    private static JsonObject OnlyPattern(string path) => PatternsOf(path).Single()!.AsObject();

    private static CommandOutcome<GuidePatternAddResponse> Add(Seeded project, string section = "GDR-2", params string[] forms) =>
        AddAs(project, TestActors.Person, section, forms);

    private static CommandOutcome<GuidePatternAddResponse> AddAs(Seeded project, Actor actor, string section = "GDR-2", params string[] forms) =>
        GuidePatternCommands.Add(new GuidePatternAddRequest(project.Path, section, forms.Length > 0 ? forms : [project.Msas[0] + "+" + project.Msas[1], project.Msas[2]]), actor);

    [Fact]
    public void AStagedPatternIsAppliedAndReadBackWithItsFormsNarrowingAndTaggedStamps()
    {
        var project = Project();
        var staged = GuidePatternCommands.Add(new GuidePatternAddRequest(project.Path, "GDR-2", [project.Msas[0] + "+" + project.Msas[1], project.Msas[2]], Pos: project.Pos), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(2, staged.Value!.Forms.Count);
        Assert.Matches("^c1:[0-9a-f]{16}$", staged.Value.Stamp);
        Assert.Empty(PatternsOf(project.Path));
        Applied(project.Path);

        var row = Guide(project.Path, select: "id,number,pattern-count,pattern,pattern-state,+patterns")["rows"]!.AsArray().Single()!;
        Assert.Equal(1, row["patternCount"]!.GetValue<int>());
        var pattern = row["patterns"]!.AsArray().Single()!;
        Assert.Equal("ok", pattern["state"]!.GetValue<string>());
        Assert.Equal(staged.Value.Id, pattern["id"]!.GetValue<string>());
        Assert.Equal(staged.Value.Stamp, pattern["stamp"]!.GetValue<string>());
        Assert.Matches("^c1:[0-9a-f]{16}$", pattern["morphemes"]!.GetValue<string>());
        Assert.Equal(project.Pos, pattern["pos"]!.GetValue<string>());
        Assert.Equal("person", pattern["class"]!.GetValue<string>());
        Assert.Null(pattern["retired"]);
        Assert.StartsWith(GuidePatternBlock.NamePrefix, pattern["name"]!.GetValue<string>());
        var forms = pattern["forms"]!.AsArray();
        Assert.Equal(2, forms.Count);
        Assert.Equal([project.Msas[0], project.Msas[1]], forms[0]!["morphemes"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Equal([project.Msas[2]], forms[1]!["morphemes"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Equal([staged.Value.Id], row["pattern"]!.AsArray().Select(m => m!.GetValue<string>()));

        var records = GdrQuery.ListWhole(new GdrListRequest(project.Path)).Value!.Records;
        Assert.DoesNotContain(records, record => record.Title.StartsWith(GuidePatternBlock.NamePrefix, StringComparison.Ordinal));
        Assert.DoesNotContain(records, record => record.Title == forms[0]!["name"]!.GetValue<string>());
    }

    // With no agent or lane named, the command line's identity is the computer's account name.
    private const string Account = "account-zebra";

    private static IDisposable NoAgentOrLane() => AmbientEnvironment.Push(new Dictionary<string, string?>
        { [MotifSettings.Agent.Name] = null, [MotifSettings.Lane.Name] = null });

    [Fact]
    public void APersonsGuideWritesNeverPutTheAccountNameInTheProjectFile()
    {
        using var unnamed = NoAgentOrLane();
        var person = Actor.Person(Actor.CliPrefix + Account);
        var project = Project();
        Assert.True(AddAs(project, person).Succeeded);
        Assert.True(GuideSourceCommands.Add(new GuideSourceAddRequest(project.Path, "grammar", "A Grammar of Koro",
            Citation: "Smith 1998", Edition: "2"), person).Succeeded);
        Applied(project.Path);
        var id = OnlyPattern(project.Path)["id"]!.GetValue<string>();
        Assert.True(GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, id), person).Succeeded);
        Applied(project.Path);
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), person).Succeeded);
        Applied(project.Path);
        Assert.DoesNotContain(Account, File.ReadAllText(project.Path), StringComparison.Ordinal);

        var stale = ProjectWithOnePatternAndClaimEdit();
        var reaffirmed = GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(stale.Path, "holds"), person);
        Assert.True(reaffirmed.Succeeded, reaffirmed.Refusal?.Code + ": " + reaffirmed.Refusal?.Message);
        Applied(stale.Path);
        Assert.DoesNotContain(Account, File.ReadAllText(stale.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnnamedAutonomousAgentStillRetiresItsOwnPatternAndLeavesNoAccountName()
    {
        using var unnamed = NoAgentOrLane();
        var agent = Actor.Agent(Actor.CliPrefix + Account);
        var project = Project();
        Assert.True(AddAs(project, agent).Succeeded);
        Applied(project.Path);
        var id = OnlyPattern(project.Path)["id"]!.GetValue<string>();

        var retired = GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), agent);

        Assert.True(retired.Succeeded, retired.Refusal?.Code + ": " + retired.Refusal?.Message);
        Applied(project.Path);
        Assert.DoesNotContain(Account, File.ReadAllText(project.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheFormWithNoMorphemeIsStoredAndReadAsNone()
    {
        var project = Project();
        Assert.True(Add(project, "GDR-2", project.Msas[0], GuidePatternBlock.NoneForm).Succeeded);
        Applied(project.Path);
        var pattern = OnlyPattern(project.Path);
        Assert.Equal("ok", pattern["state"]!.GetValue<string>());
        var forms = pattern["forms"]!.AsArray();
        Assert.Equal(GuidePatternBlock.NoneForm, forms[1]!["name"]!.GetValue<string>());
        Assert.Empty(forms[1]!["morphemes"]!.AsArray());
    }

    [Fact]
    public void ARefusedStageLeavesNothingAndAnAgentMustCiteARealSection()
    {
        var project = Project();
        string Refused(params string[] forms) => Add(project, "GDR-2", forms).Refusal!.Code;
        Assert.Equal(RefusalCodes.GuidePatternInvalid, Refused(project.Msas[0]));
        Assert.Equal(RefusalCodes.GuidePatternInvalid, Refused(project.Msas[0], project.Msas[0]));
        Assert.Equal(RefusalCodes.GuidePatternInvalid, Refused(project.Msas[0], "nonsense"));
        Assert.Equal(RefusalCodes.GuidePatternInvalid, Refused(GuidePatternBlock.NoneForm, GuidePatternBlock.NoneForm));
        // A morph in every form is shared material, not what differs.
        Assert.Equal(RefusalCodes.GuidePatternInvalid, Refused(project.Msas[0] + "+" + project.Msas[1], project.Msas[0] + "+" + project.Msas[2]));
        Assert.Equal(RefusalCodes.GuidePatternInvalid, GuidePatternCommands.Add(new GuidePatternAddRequest(project.Path, "GDR-2",
            [project.Msas[0], project.Msas[1]], Pos: project.Wrong), TestActors.Person).Refusal!.Code);
        Assert.False(Add(project, "GDR-404").Succeeded);
        Assert.False(AddAs(project, TestActors.McpAs("agent-a"), "GDR-404").Succeeded);
        Assert.True(AddAs(project, TestActors.McpAs("agent-a")).Succeeded);
        Applied(project.Path);
        Assert.Equal("agent", OnlyPattern(project.Path)["class"]!.GetValue<string>());
    }

    [Fact]
    public void ARetiredPatternIsKeptReadsRetiredAndItsFormsDoNotChange()
    {
        var project = ProjectWithOnePattern();
        var before = OnlyPattern(project.Path);
        var id = before["id"]!.GetValue<string>();

        var retired = GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), TestActors.Person);
        Assert.True(retired.Succeeded, retired.Refusal?.Message);
        Applied(project.Path);
        var after = OnlyPattern(project.Path);
        Assert.Equal(id, after["id"]!.GetValue<string>());
        Assert.Equal("retired", after["state"]!.GetValue<string>());
        Assert.Equal(["retired"], Guide(project.Path)["rows"]!.AsArray().Single()!["patternState"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Matches("^cli[ :]", after["retired"]!.GetValue<string>());
        Assert.Equal(before["forms"]!.ToJsonString(), after["forms"]!.ToJsonString());
        Assert.Equal(before["stamp"]!.GetValue<string>(), after["stamp"]!.GetValue<string>());

        Assert.Equal(RefusalCodes.GuidePatternInvalid, GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuidePatternNotFound, GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, "nonsense"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuidePatternNotFound, GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, before["forms"]![0]!["id"]!.GetValue<string>()), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void AnAgentsPatternCountsOnceAppliedAndAPersonApprovesItToThePersonTierWithoutChangingWhatItCounts()
    {
        var project = ProjectWithOneAgentPattern();
        var before = OnlyPattern(project.Path);
        var id = before["id"]!.GetValue<string>();
        Assert.Equal("agent", before["tier"]!.GetValue<string>());
        Assert.Equal("ok", before["state"]!.GetValue<string>());

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, id), TestActors.McpAs("lane-a")).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuidePatternNotFound, GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, "nonsense"), TestActors.Person).Refusal!.Code);

        var approved = GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, id), TestActors.Person);
        Assert.True(approved.Succeeded, approved.Refusal?.Message);
        Applied(project.Path);
        var after = OnlyPattern(project.Path);
        Assert.Equal("approved", after["tier"]!.GetValue<string>());
        Assert.Equal("agent", after["class"]!.GetValue<string>());
        Assert.Matches("^cli[ :]", after["approved"]!.GetValue<string>());
        Assert.Equal("ok", after["state"]!.GetValue<string>());
        Assert.Equal(before["forms"]!.ToJsonString(), after["forms"]!.ToJsonString());
        Assert.Equal(before["stamp"]!.GetValue<string>(), after["stamp"]!.GetValue<string>());

        Assert.Equal(RefusalCodes.GuidePatternInvalid, GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, id), TestActors.Person).Refusal!.Code);
        var refused = GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), TestActors.McpAs("lane-a"));
        Assert.Equal(RefusalCodes.GuidePatternApprovedPersonOnly, refused.Refusal?.Code);
        Assert.Contains("Nothing to apply", ApplyOutcome(project.Path, out var appliedAnything), StringComparison.Ordinal);
        Assert.False(appliedAnything);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), TestActors.Person).Succeeded);
        Applied(project.Path);
        Assert.Equal("retired", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void AnAgentCannotApplyARetirementItStagedBeforeAPersonApprovedThePattern()
    {
        var project = ProjectWithOneAgentPattern();
        var id = OnlyPattern(project.Path)["id"]!.GetValue<string>();
        var created = ProposalCommands.New(new NewDraftRequest(project.Path, MotifProductVersion.CurrentText, "retire-draft", "Retire"), TestActors.McpAs("lane-a"));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var draftId = created.Value!.ProposalId;
        var staged = GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id, "retire-draft"), TestActors.McpAs("lane-a"));
        Assert.True(staged.Succeeded, staged.Refusal?.Code + ": " + staged.Refusal?.Message);
        Assert.True(GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, id), TestActors.Person).Succeeded);
        Applied(project.Path);
        Assert.Equal("approved", OnlyPattern(project.Path)["tier"]!.GetValue<string>());

        var refused = PendingChangesWorkflow.Apply(new ApplyRequest(project.Path, MotifProductVersion.CurrentText, draftId, TestActors.McpAs("lane-a"), Attribution: new ApplyAttribution("Retire the pattern")));
        Assert.Equal(RefusalCodes.GuidePatternApprovedPersonOnly, refused.Refusal?.Code);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
        Assert.Equal("approved", OnlyPattern(project.Path)["tier"]!.GetValue<string>());
    }

    [Fact]
    public void ARetiredPatternCannotBeApproved()
    {
        var project = ProjectWithOnePattern();
        var id = OnlyPattern(project.Path)["id"]!.GetValue<string>();
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), TestActors.Person).Succeeded);
        Applied(project.Path);
        Assert.Equal(RefusalCodes.GuidePatternInvalid, GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, id), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void AnAgentRetiresOnlyItsOwnPatternsAndAPersonRetiresAny()
    {
        var project = Project();
        Assert.True(AddAs(project, TestActors.McpAs("lane-a")).Succeeded);
        Assert.True(Add(project, "GDR-2", project.Msas[3], project.Msas[4]).Succeeded);
        Applied(project.Path);
        var patterns = PatternsOf(project.Path);
        var agents = patterns.Single(p => p!["class"]!.GetValue<string>() == "agent")!["id"]!.GetValue<string>();
        var persons = patterns.Single(p => p!["class"]!.GetValue<string>() == "person")!["id"]!.GetValue<string>();

        Assert.Equal(RefusalCodes.GuidePatternNotYours, GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, persons), TestActors.McpAs("lane-a")).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuidePatternNotYours, GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, agents), TestActors.McpAs("lane-b")).Refusal!.Code);
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, agents), TestActors.McpAs("lane-a")).Succeeded);
        Applied(project.Path);
        Assert.Equal("retired", PatternsOf(project.Path).Single(p => p!["id"]!.GetValue<string>() == agents)!["state"]!.GetValue<string>());
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, persons), TestActors.Person).Succeeded);
    }

    [Fact]
    public void TwoRetirementsOfDifferentPatternsBothStandAndNothingIsDeleted()
    {
        var project = Project();
        Assert.True(Add(project, "GDR-2", project.Msas[0], project.Msas[1]).Succeeded);
        Assert.True(Add(project, "GDR-2", project.Msas[3], project.Msas[4]).Succeeded);
        Applied(project.Path);
        var ids = PatternsOf(project.Path).Select(p => p!["id"]!.GetValue<string>()).ToArray();
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, ids[0]), TestActors.Person).Succeeded);
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, ids[1]), TestActors.Person).Succeeded);
        Applied(project.Path);

        var after = PatternsOf(project.Path);
        Assert.Equal(ids, after.Select(p => p!["id"]!.GetValue<string>()));
        Assert.All(after, pattern => Assert.Equal("retired", pattern!["state"]!.GetValue<string>()));
        Assert.All(after, pattern => Assert.Equal(2, pattern!["forms"]!.AsArray().Count));
    }

    [Fact]
    public void AChangedClaimOrAChangedLinkedAnalysisReadsStaleAndAnUnrelatedEditDoesNot()
    {
        var project = ProjectWithOnePattern();
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        // Text outside How it works, Exceptions and Decisions is not part of the claim.
        EditGuide(project.Path, cache =>
        {
            var section = Section(cache, "GDR-2");
            section.DiscussionOA ??= cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("An unrelated note.", cache.DefaultAnalWs);
        });
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        EditGuide(project.Path, cache =>
        {
            var section = Section(cache, "GDR-2");
            section.DiscussionOA ??= cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            if (!cache.LangProject.StylesOC.Any(style => style.Name == "Heading 2"))
            {
                var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
                cache.LangProject.StylesOC.Add(style);
                style.Name = "Heading 2";
                style.Type = StyleType.kstParagraph;
            }
            foreach (var (text, heading) in new[] { ("How it works", true), ("The claim changed.", false) })
            {
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                section.DiscussionOA.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(text, cache.DefaultAnalWs);
                if (heading) paragraph.StyleName = "Heading 2";
            }
        });
        var stale = OnlyPattern(project.Path);
        Assert.Equal("stale", stale["state"]!.GetValue<string>());
        Assert.Contains(stale["problems"]!.AsArray(), problem => problem!.GetValue<string>().StartsWith("stale-claim", StringComparison.Ordinal));
        Assert.Equal(["stale"], Guide(project.Path, "pattern-state has stale")["rows"]!.AsArray().Single()!["patternState"]!.AsArray().Select(s => s!.GetValue<string>()));
    }

    [Fact]
    public void AGlossOnALinkedAnalysisStalesThePatternThatNamesIt()
    {
        var project = ProjectWithOnePatternAndGloss();
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
        EditGuide(project.Path, cache => SetGloss(cache, project.Msas[2], cache.DefaultAnalWs, "new gloss", create: false));
        var stale = OnlyPattern(project.Path);
        Assert.Equal("stale", stale["state"]!.GetValue<string>());
        Assert.Contains(stale["problems"]!.AsArray(), problem => problem!.GetValue<string>().StartsWith("stale-morphemes", StringComparison.Ordinal));
    }

    [Fact]
    public void ABlockWithNoStampLineIsUnreadableNotUnstamped()
    {
        var project = ProjectWithOnePattern();
        var guid = CanonicalId.Parse(OnlyPattern(project.Path)["id"]!.GetValue<string>()).ToGuid();
        EditGuide(project.Path, cache =>
        {
            var item = (ICmPossibility)cache.ServiceLocator.ObjectRepository.GetObject(guid);
            var paragraph = item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single(p => p.Contents.Text.StartsWith("stamp: ", StringComparison.Ordinal));
            item.DiscussionOA.ParagraphsOS.Remove(paragraph);
        });
        var pattern = OnlyPattern(project.Path);
        Assert.Equal("unreadable", pattern["state"]!.GetValue<string>());
        Assert.Contains(pattern["problems"]!.AsArray(), problem => problem!.GetValue<string>().Contains("stamp", StringComparison.Ordinal));
    }

    private static void Recapture(string path) =>
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

    private static void SetClaim(LcmCache cache, string text)
    {
        var section = Section(cache, "GDR-2");
        section.DiscussionOA ??= cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
        if (!cache.LangProject.StylesOC.Any(style => style.Name == "Heading 2"))
        {
            var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
            cache.LangProject.StylesOC.Add(style);
            style.Name = "Heading 2";
            style.Type = StyleType.kstParagraph;
        }
        foreach (var (line, heading) in new[] { ("How it works", true), (text, false) })
        {
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(line, cache.DefaultAnalWs);
            if (heading) paragraph.StyleName = "Heading 2";
        }
    }

    private static void SetGloss(LcmCache cache, string msa, int ws, string text, bool create)
    {
        var analysis = (IMoStemMsa)cache.ServiceLocator.ObjectRepository.GetObject(CanonicalId.Parse(msa).ToGuid());
        var entry = (ILexEntry)analysis.Owner;
        ILexSense sense;
        if (create)
        {
            sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = analysis;
        }
        else sense = entry.SensesOS.Single();
        sense.Gloss.set_String(ws, TsStringUtils.MakeString(text, ws));
    }

    [Fact]
    public void ADanglingPatternWhoseClaimAlsoChangedReadsDanglingAndARetiredStaleOneReadsRetired()
    {
        var project = ProjectWithOnePattern();
        EditGuide(project.Path, cache => SetClaim(cache, "A new claim."));
        Assert.Equal("stale", OnlyPattern(project.Path)["state"]!.GetValue<string>());
        EditGuide(project.Path, cache => ((ILexEntry)cache.ServiceLocator.ObjectRepository.GetObject(CanonicalId.Parse(project.Msas[2]).ToGuid()).Owner).Delete());
        var dangling = OnlyPattern(project.Path);
        Assert.Equal("dangling", dangling["state"]!.GetValue<string>());
        Assert.DoesNotContain(dangling["problems"]!.AsArray(), problem => problem!.GetValue<string>().StartsWith("stale", StringComparison.Ordinal));

        var other = ProjectWithOnePatternAndStaleClaim();
        var id = OnlyPattern(other.Path)["id"]!.GetValue<string>();
        Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(other.Path, id), TestActors.Person).Succeeded);
        Applied(other.Path);
        Assert.Equal("retired", OnlyPattern(other.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void AGlossEditThatOnlyChangesWhitespaceOrAddsAWritingSystemDoesNotStaleAndARealChangeDoes()
    {
        var project = Project();
        EditGuide(project.Path, cache => SetGloss(cache, project.Msas[2], cache.DefaultAnalWs, "dog", create: true));
        Recapture(project.Path);
        Assert.True(Add(project).Succeeded);
        Applied(project.Path);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        EditGuide(project.Path, cache => SetGloss(cache, project.Msas[2], cache.DefaultAnalWs, "  dog  ", create: false));
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        EditGuide(project.Path, cache =>
        {
            cache.ServiceLocator.WritingSystemManager.GetOrSet("fr", out var french);
            SetGloss(cache, project.Msas[2], french.Handle, "chien", create: false);
        });
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        EditGuide(project.Path, cache => SetGloss(cache, project.Msas[2], cache.DefaultAnalWs, "cat", create: false));
        Assert.Equal("stale", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    private static ICmPossibility Section(LcmCache cache, string number) =>
        cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == number);

    private static void EditGuide(string path, Action<LcmCache> edit)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => edit(cache));
        new FwDataProjectLoader().Save(cache);
    }

    [Fact]
    public void ADeletedAnalysisReadsDanglingAWrongClassNarrowingToo()
    {
        var project = ProjectWithOnePosPattern();
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                ((ILexEntry)cache.ServiceLocator.ObjectRepository.GetObject(CanonicalId.Parse(project.Msas[2]).ToGuid()).Owner).Delete());
            new FwDataProjectLoader().Save(cache);
        }
        Assert.Equal("dangling", OnlyPattern(project.Path)["state"]!.GetValue<string>());
        Assert.Equal(["dangling"], Guide(project.Path, "pattern-state has dangling")["rows"]!.AsArray().Single()!["patternState"]!.AsArray().Select(s => s!.GetValue<string>()));

        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.ObjectRepository.GetObject(CanonicalId.Parse(project.Pos).ToGuid()).Delete());
            new FwDataProjectLoader().Save(cache);
        }
        Assert.Contains(OnlyPattern(project.Path)["problems"]!.AsArray(), problem => problem!.GetValue<string>().Contains("narrowing", StringComparison.Ordinal));
    }

    [Fact]
    public void AHandBrokenFormOrALostNameReadsUnreadableAndNeverBecomesASection()
    {
        var project = ProjectWithOnePattern();
        var pattern = OnlyPattern(project.Path);
        var patternGuid = CanonicalId.Parse(pattern["id"]!.GetValue<string>()).ToGuid();
        var formGuid = CanonicalId.Parse(pattern["forms"]!.AsArray()[1]!["id"]!.GetValue<string>()).ToGuid();

        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var item = (ICmPossibility)cache.ServiceLocator.ObjectRepository.GetObject(patternGuid);
                item.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("1SG.POSS versus GEN.PL", cache.DefaultAnalWs));
            });
            new FwDataProjectLoader().Save(cache);
        }
        var renamed = OnlyPattern(project.Path);
        Assert.Equal("unreadable", renamed["state"]!.GetValue<string>());
        Assert.Contains(renamed["problems"]!.AsArray(), problem => problem!.GetValue<string>().StartsWith("name-prefix-lost", StringComparison.Ordinal));
        var records = GdrQuery.ListWhole(new GdrListRequest(project.Path)).Value!.Records;
        Assert.DoesNotContain(records, record => record.Title.Contains("1SG.POSS", StringComparison.Ordinal));

        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var form = (ICmPossibility)cache.ServiceLocator.ObjectRepository.GetObject(formGuid);
                ((IStTxtPara)form.DiscussionOA.ParagraphsOS[0]).Contents = TsStringUtils.MakeString("just words", cache.DefaultAnalWs);
            });
            new FwDataProjectLoader().Save(cache);
        }
        Assert.Equal("unreadable", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void AnEmptyTrailingParagraphDoesNotMakeAPatternUnreadable()
    {
        var project = ProjectWithOnePattern();
        var guid = CanonicalId.Parse(OnlyPattern(project.Path)["id"]!.GetValue<string>()).ToGuid();
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var item = (ICmPossibility)cache.ServiceLocator.ObjectRepository.GetObject(guid);
                var empty = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                item.DiscussionOA.ParagraphsOS.Add(empty);
                empty.Contents = TsStringUtils.MakeString("", cache.DefaultAnalWs);
            });
            new FwDataProjectLoader().Save(cache);
        }
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void ASectionWithManyPatternsPagesByFollowingNextToTheEndAndShowsEveryPatternOnce()
    {
        var project = Project();
        const int Count = 33;
        for (var i = 0; i < Count; i++) Assert.True(Add(project, "GDR-2", project.Msas[0], project.Msas[1 + i % 5]).Succeeded);
        Applied(project.Path);

        var seen = new List<string>();
        var where = "number is GDR-2";
        var pages = 0;
        while (true)
        {
            var page = Guide(project.Path, where)["rows"]!.AsArray().Single()!["patterns"]!.AsArray();
            pages++;
            seen.AddRange(page.Where(item => item!.AsObject().ContainsKey("forms")).Select(item => item!["id"]!.GetValue<string>()));
            if (page.Count == 0 || !page[^1]!.AsObject().ContainsKey("next")) break;
            var next = page[^1]!["next"]!.GetValue<string>();
            const string Marker = "pattern has ";
            var start = next.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length;
            var named = next[start..next.IndexOf('\'', start)];
            Assert.Equal(Count - seen.Count, page[^1]!["omitted"]!.GetValue<int>());
            Assert.Equal(Count - seen.Count, named.Split(',').Length);
            where = "number is GDR-2 and pattern has " + named;
            Assert.True(pages < Count, "paging does not end");
        }
        Assert.True(pages > 2, "33 patterns need several pages");
        Assert.Equal(Count, seen.Count);
        Assert.Equal(Count, seen.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void AStagedPatternWhoseAnalysisIsGoneBeforeApplyIsRefusedAndWritesNothing()
    {
        var project = Project();
        Assert.True(Add(project).Succeeded);
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var msa = cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(CanonicalId.Parse(project.Msas[0]).ToGuid());
                msa.Cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(msa.Owner.Guid).Delete();
            });
            new FwDataProjectLoader().Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.Path), RootFor(project.Path)).Succeeded);
        var said = ApplyOutcome(project.Path, out var applied);
        Assert.False(applied, said);
        Assert.Contains("does not read back", said, StringComparison.Ordinal);
        Assert.Empty(PatternsOf(project.Path));
    }

    // Applies the pending changes and returns the refusal code and message, or null when they applied.
    private static (string Code, string Message)? ApplyRefusal(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            var outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person, null), dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
            if (outcome.Succeeded && outcome.Value!.Applied) return null;
            return (outcome.Refusal?.Code ?? "", outcome.Refusal?.Message + " " + outcome.Value?.Summary);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private const string ChangedClaim = "## How it works\n\nThe claim changed.";

    private static void StageClaimEdit(string path, string section = "GDR-2")
    {
        var edit = GdrEditCommands.Edit(new GdrEditRequest(path, section, ChangedClaim), TestActors.Person);
        Assert.True(edit.Succeeded, edit.Refusal?.Code + ": " + edit.Refusal?.Message);
    }

    // Trial then Apply of the pending changes, which must leave the project with the Trial's grammar (#1802).
    [Theory]
    [InlineData("retire")]
    [InlineData("approve")]
    [InlineData("reaffirm")]
    public async Task APatternOperationApplyWithTheTrialsGrammar(string operation)
    {
        var project = ProjectWithOnePattern();
        var id = OnlyPattern(project.Path)["id"]!.GetValue<string>();
        var version = MotifProductVersion.CurrentText;
        var put = PendingChanges.Put(new PutPendingChangeRequest(project.Path, version,
            PendingChanges.Load(new PendingChangesRequest(project.Path, version)).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(project.Wordform).Value, ParityWord, OriginPage: "Texts")), TestActors.Person);
        Assert.True(put.Succeeded, put.Refusal?.Message);
        switch (operation)
        {
            case "retire": Assert.True(GuidePatternCommands.Retire(new GuidePatternRetireRequest(project.Path, id), TestActors.Person).Succeeded); break;
            case "approve": Assert.True(GuidePatternCommands.Approve(new GuidePatternApproveRequest(project.Path, id), TestActors.Person).Succeeded); break;
            default:
                StageClaimEdit(project.Path);
                Assert.True(GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "wording only"), TestActors.Person).Succeeded);
                break;
        }

        var bound = TimeSpan.FromMinutes(5);
        var parserPath = fixture.FakeParserPath;
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(project.Path), parserPath));
        var pending = PendingChanges.Load(new PendingChangesRequest(project.Path, version)).Value!;
        await DraftTrials.RunAsync(project.Path, pending.DraftId!, [ParityWord], runner);
        await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle after Trial", bound);
        pending = PendingChanges.Load(new PendingChangesRequest(project.Path, version)).Value!;

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(project.Path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parserPath)),
            "Apply to finish with parity receipt", bound);

        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);
    }

    [Fact]
    public void ApplyIsRefusedWhileAProposalLeavesAPatternStaleAndWritesNothing()
    {
        var project = ProjectWithOnePatternAndClaimEdit();

        var refused = ApplyRefusal(project.Path);

        Assert.NotNull(refused);
        Assert.Equal("apply.stale-links", refused!.Value.Code);
        Assert.Contains("GDR-2: 1 (stale)", refused.Value.Message, StringComparison.Ordinal);
        Assert.Contains("motif guide reaffirm --project <fwdata> --reason", refused.Value.Message, StringComparison.Ordinal);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void OneScopedReaffirmWithAReasonLetsTheProposalApplyAndTheReasonIsKept()
    {
        using var unnamed = NoAgentOrLane();
        var project = ProjectWithOnePatternAndClaimEdit();

        var reaffirmed = GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "  Wording only; the split still holds  "), TestActors.Person);

        Assert.True(reaffirmed.Succeeded, reaffirmed.Refusal?.Code + ": " + reaffirmed.Refusal?.Message);
        Assert.Equal(1, reaffirmed.Value!.Total);
        Assert.Equal("GDR-2", reaffirmed.Value.Patterns.Single().Abbreviation);
        Assert.Equal("claim", reaffirmed.Value.Patterns.Single().Why);
        Assert.Null(ApplyRefusal(project.Path));
        Recapture(project.Path);
        var pattern = OnlyPattern(project.Path);
        Assert.Equal("ok", pattern["state"]!.GetValue<string>());
        var line = Assert.Single(pattern["reaffirmed"]!.AsArray())!.GetValue<string>();
        Assert.EndsWith("Wording only; the split still holds", line, StringComparison.Ordinal);
        Assert.Contains(" cli | Wording", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AReaffirmWithoutAReasonIsRefusedAndStagesNothing()
    {
        var project = ProjectWithOnePatternAndClaimEdit();

        foreach (var reason in new[] { "", "   ", "two\nlines", new string('x', GuidePatternBlock.MaxReasonLength + 1) })
        {
            var refused = GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, reason), TestActors.Person);
            Assert.False(refused.Succeeded);
            Assert.Equal("guide-pattern.reason-required", refused.Refusal!.Code);
        }
        Assert.Equal("apply.stale-links", ApplyRefusal(project.Path)!.Value.Code);
    }

    [Fact]
    public void AProposalThatLeavesNoPatternStaleStillApplies()
    {
        var project = ProjectWithOnePattern();
        StageClaimEdit(project.Path, "GDR-1");

        Assert.Null(ApplyRefusal(project.Path));
        Recapture(project.Path);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void StalenessAlreadyInTheProjectDoesNotBlockAnUnrelatedProposalAndASectionReaffirmClearsIt()
    {
        var project = ProjectWithOnePatternAndStaleClaim();
        Assert.Equal("stale", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        StageClaimEdit(project.Path, "GDR-1");
        Assert.Null(ApplyRefusal(project.Path));
        Recapture(project.Path);

        // This Draft makes nothing stale, so the unscoped command has nothing to do; the section scope clears it.
        var none = GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "reread"), TestActors.Person);
        Assert.Equal("guide-pattern.nothing-stale", none.Refusal!.Code);
        var cleared = GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "Reread after Send/Receive; still correct", "GDR-2"), TestActors.Person);
        Assert.True(cleared.Succeeded, cleared.Refusal?.Code + ": " + cleared.Refusal?.Message);
        Assert.Null(ApplyRefusal(project.Path));
        Recapture(project.Path);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void AnIdentityWithSpacesIsKeptWholeAndReadsBack()
    {
        using var named = AmbientEnvironment.Push(new Dictionary<string, string?>
            { [MotifSettings.Agent.Name] = null, [MotifSettings.Lane.Name] = "lane worker" });
        var project = ProjectWithOnePatternAndClaimEdit();

        var reaffirmed = GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "still holds | really"), TestActors.Person);
        Assert.True(reaffirmed.Succeeded, reaffirmed.Refusal?.Code + ": " + reaffirmed.Refusal?.Message);
        Assert.Null(ApplyRefusal(project.Path));
        Recapture(project.Path);
        var line = Assert.Single(OnlyPattern(project.Path)["reaffirmed"]!.AsArray())!.GetValue<string>();
        Assert.Contains("cli:lane worker | still holds | really", line, StringComparison.Ordinal);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void ADraftEditedAfterTheReaffirmReadsStaleAgainAndIsRefused()
    {
        var project = ProjectWithOnePatternAndClaimEdit();
        Assert.True(GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "wording only"), TestActors.Person).Succeeded);
        var again = GdrEditCommands.Edit(new GdrEditRequest(project.Path, "GDR-2", "## How it works\n\nA second, different claim."), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);

        Assert.Equal("apply.stale-links", ApplyRefusal(project.Path)!.Value.Code);
    }

    [Fact]
    public void AClaimEditTouchesAnAlreadyStalePatternSoItNeedsAReaffirmAndAMorphemeChangeAloneIsReaffirmable()
    {
        var project = ProjectWithOnePatternAndGloss();
        EditGuide(project.Path, cache => SetGloss(cache, project.Msas[2], cache.DefaultAnalWs, "changed gloss", create: false));
        Recapture(project.Path);
        var pattern = OnlyPattern(project.Path);
        Assert.Equal("stale", pattern["state"]!.GetValue<string>());
        Assert.Contains(pattern["problems"]!.AsArray(), problem => problem!.GetValue<string>().Contains("reaffirm --section ", StringComparison.Ordinal));

        StageClaimEdit(project.Path);
        var refused = ApplyRefusal(project.Path);
        Assert.Equal("apply.stale-links", refused!.Value.Code);
        Assert.DoesNotContain("[--section", refused.Value.Message, StringComparison.Ordinal);

        Assert.True(GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "gloss only"), TestActors.Person).Succeeded);
        Assert.Null(ApplyRefusal(project.Path));
        Recapture(project.Path);
        Assert.Equal("ok", OnlyPattern(project.Path)["state"]!.GetValue<string>());
    }

    [Fact]
    public void ADanglingPatternTheProposalTouchesIsRefusedWithARetireNextStepAndCannotBeReaffirmed()
    {
        var project = ProjectWithOnePatternAndDeletedAnalysis();
        Assert.Equal("dangling", OnlyPattern(project.Path)["state"]!.GetValue<string>());

        StageClaimEdit(project.Path);
        var refused = ApplyRefusal(project.Path);
        Assert.Equal("apply.dangling-links", refused!.Value.Code);
        Assert.Contains("guide pattern retire", refused.Value.Message, StringComparison.Ordinal);
        Assert.Equal("guide-pattern.nothing-stale", GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "x"), TestActors.Person).Refusal!.Code);

        var unrelated = ProjectWithOnePatternAndDeletedAnalysis();
        StageClaimEdit(unrelated.Path, "GDR-1");
        Assert.Null(ApplyRefusal(unrelated.Path));
    }

    [Fact]
    public void ASectionScopeNamesAKnownSectionAndOnlyReaffirmsStalenessThere()
    {
        var project = ProjectWithOnePatternAndClaimEdit();

        Assert.Equal("guide.not-found", GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "x", "GDR-404"), TestActors.Person).Refusal!.Code);
        Assert.Equal("guide-pattern.nothing-stale", GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "x", "GDR-1"), TestActors.Person).Refusal!.Code);
        Assert.True(GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "x", "GDR-2"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnAgentReaffirmsOnlyItsOwnPatternsAndNeverAPersons()
    {
        var project = ProjectWithOneAgentPattern();
        StageClaimEdit(project.Path);

        var own = GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(project.Path, "holds"), TestActors.McpAs("lane-a"));
        Assert.True(own.Succeeded, own.Refusal?.Code + ": " + own.Refusal?.Message);

        var persons = ProjectWithOnePatternAndClaimEdit();
        Assert.Equal(RefusalCodes.GuidePatternNotYours, GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(persons.Path, "holds"), TestActors.McpAs("lane-a")).Refusal!.Code);
        Assert.True(GuidePatternCommands.Reaffirm(new GuideReaffirmRequest(persons.Path, "a person may"), TestActors.Person).Succeeded);
    }

    private sealed record Route(string Kind, object After);

    private static IEnumerable<Route> GenericRoutes() =>
    [
        new(TextParagraphsOperationKinds.Set, new
        {
            field = "CmPossibility.Discussion", order = new object?[] { null }, removed = Array.Empty<string>(), expected = new { },
            changed = new[] { new { index = 0, key = (string?)null, style = (string?)null, runs = new[] { new { text = "class: person", ws = "en" } } } },
        }),
        new(CmPossibilityNameOperationKinds.SetName, new { ws = "en", text = "renamed" }),
        new(CmPossibilityNameOperationKinds.ClearName, new { ws = "en" }),
        new(CmPossibilityAbbreviationOperationKinds.SetAbbreviation, new { ws = "en", text = "x" }),
        new(CmPossibilityAbbreviationOperationKinds.ClearAbbreviation, new { ws = "en" }),
        new(UnusedObjectDeleteOperationKinds.DeleteExceptionFeature, new { }),
        new(CustomFieldOperationKinds.SetString, new { field = "Anything", ws = "en", text = "x" }),
    ];

    private static void Engine(LcmCache cache, string kind, CanonicalId target, object after, CanonicalId? entity = null) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            OperationEffectCapture.Apply(OperationHandlerRegistry.Resolve(kind, "test"), cache,
                new OperationEnvelope(CanonicalId.Mint(), kind, entityId: entity, target: target, after: JsonSerializer.SerializeToElement(after)), []));

    private static void Refuses(LcmCache cache, string kind, CanonicalId target, object after, string message, CanonicalId? entity = null)
    {
        var thrown = Assert.ThrowsAny<Exception>(() => Engine(cache, kind, target, after, entity));
        Assert.True(thrown.Message.Contains(message, StringComparison.Ordinal), kind + ": " + thrown.Message);
    }

    [Fact]
    public void NoOtherWriteRouteChangesAPatternItemOrAForm()
    {
        var project = ProjectWithOnePattern();
        var pattern = OnlyPattern(project.Path);
        using var cache = new FwDataProjectLoader().LoadCache(project.Path);
        var section = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-1");
        var stray = SeededStrayItem.Add(cache, "GDR-2", "Evidence: expected, 1 word(s)", SeededStrayItem.OldEvidenceLines);
        var patternId = CanonicalId.Parse(pattern["id"]!.GetValue<string>());
        var formId = CanonicalId.Parse(pattern["forms"]!.AsArray()[0]!["id"]!.GetValue<string>());
        var strayId = CanonicalId.FromGuid(stray.Guid);
        var langProject = CanonicalId.FromGuid(cache.LangProject.Guid);
        const string Message = "ambiguity pattern";

        foreach (var target in new[] { patternId, formId })
        foreach (var route in GenericRoutes())
            Refuses(cache, route.Kind, target, route.After, Message);

        // The Guide's own kinds, each aimed at a pattern or a form as target or as parent.
        Refuses(cache, GdrSectionOperationKinds.Move, patternId, new { from = "", parent = "GDR-1" }, Message);
        const string NotInGuide = "is not in the Grammar Guide";
        Refuses(cache, GdrSectionOperationKinds.Move, CanonicalId.FromGuid(section.Guid), new { from = "", parent = patternId.Value }, NotInGuide);
        Refuses(cache, GdrSectionOperationKinds.Create, langProject, new { id = "GDR-77", title = "x", ws = "en", parent = patternId.Value }, NotInGuide, CanonicalId.Mint());
        var twoForms = new[]
        {
            new { entity = CanonicalId.Mint().Value, name = "a", paragraphs = new { } },
            new { entity = CanonicalId.Mint().Value, name = "b", paragraphs = new { } },
        };
        foreach (var parent in new[] { patternId, formId })
            Refuses(cache, GuidePatternOperationKinds.Create, langProject, new { parent = parent.Value, name = "Ambiguity: x", ws = "en", paragraphs = new { }, forms = twoForms }, NotInGuide, CanonicalId.Mint());
        Refuses(cache, GuidePatternOperationKinds.Retire, CanonicalId.FromGuid(section.Guid), new { by = "x", at = "2026-12-09T10:00:00Z" }, "is not a Guide ambiguity pattern");
        Refuses(cache, GuidePatternOperationKinds.Retire, strayId, new { by = "x", at = "2026-12-09T10:00:00Z" }, "is not a Guide ambiguity pattern");

        // A block cannot be forged onto an ordinary section or an owned item.
        var owned = OwnedItem(cache, "Plain item", ["prose"]);
        Refuses(cache, TextParagraphsOperationKinds.Set, CanonicalId.FromGuid(owned.Guid), FenceAtIndex(0, [null]), "guide pattern add");
        Refuses(cache, TextParagraphsOperationKinds.Set, CanonicalId.FromGuid(section.Guid), FenceAtIndex(0, [null]), "guide pattern add");
    }

    private static object FenceAtIndex(int index, object?[] order) => new
    {
        field = "CmPossibility.Discussion", order, removed = Array.Empty<string>(), expected = new { },
        changed = new[] { new { index, key = (string?)null, style = (string?)null, runs = new[] { new { text = GuidePatternBlock.OpeningFence, ws = "en" } } } },
    };

    [Fact]
    public void AnItemCannotBecomeAPatternByAFenceThatBecomesFirstInTwoSteps()
    {
        var project = Project();
        using var cache = new FwDataProjectLoader().LoadCache(project.Path);
        var item = OwnedItem(cache, "Any name", ["prose"]);
        var prose = item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single();
        var target = CanonicalId.FromGuid(item.Guid);
        const string Field = "CmPossibility.Discussion";

        // Step one is allowed: the fence is the second paragraph, so the item is still plain.
        Engine(cache, TextParagraphsOperationKinds.Set, target, new
        {
            field = Field, order = new object?[] { KeyOf(prose), null }, removed = Array.Empty<string>(),
            expected = new Dictionary<string, object> { [KeyOf(prose)] = Held(prose) },
            changed = new[] { new { index = 1, key = (string?)null, style = (string?)null, runs = new[] { new { text = GuidePatternBlock.OpeningFence, ws = "en" } } } },
        });
        Assert.False(GdrSectionSupport.IsPatternItem(item));

        // Step two drops paragraph one, so the fence is first with no changed entry.
        Refuses(cache, TextParagraphsOperationKinds.Set, target, new
        {
            field = Field, order = new[] { KeyOf(item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Last()) }, removed = new[] { KeyOf(prose) },
            expected = new Dictionary<string, object> { [KeyOf(prose)] = Held(prose) }, changed = Array.Empty<object>(),
        }, "ambiguity pattern");
    }

    private static string KeyOf(IStTxtPara paragraph) => OperationSlotRegistry.MemberKey(CanonicalId.FromGuid(paragraph.Guid));

    private static object Held(IStTxtPara paragraph) => new
    {
        text = paragraph.Contents.Text, style = paragraph.StyleName ?? "", runs = TextParagraphsHandler.Digest(paragraph),
    };

    // An item owned by GDR-2 with plain paragraphs, which no write route may turn into a pattern.
    private static ICmPossibility OwnedItem(LcmCache cache, string name, string[] paragraphs)
    {
        ICmPossibility? item = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analysis = cache.DefaultAnalWs;
            var owner = services.GetInstance<ICmPossibilityRepository>().AllInstances().Single(candidate => candidate.Abbreviation.get_String(analysis).Text == "GDR-2");
            item = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), owner);
            item.Name.set_String(analysis, TsStringUtils.MakeString(name, analysis));
            var text = services.GetInstance<IStTextFactory>().Create();
            item.DiscussionOA = text;
            foreach (var line in paragraphs)
            {
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                text.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(line, analysis);
            }
        });
        return item!;
    }

    [Fact]
    public void AnAppliedPatternCoversAWordThroughTheRealGuideAndItsNarrowingCarriers()
    {
        var project = ProjectWithOnePosPattern();
        using var cache = new FwDataProjectLoader().LoadCache(project.Path);
        SIL.Motif.Contract.Query.Readings.WordReading Reading(params string[] msas) => new([.. msas.Select((msa, at) =>
            new SIL.Motif.Contract.Query.Readings.ReadingMorph(msa, msa, "", new SIL.Motif.Contract.Query.Readings.MorphPlace.Placed([new SIL.Motif.Contract.Query.Readings.MorphSpan(at, at + 1)]), null, null, (at == 0 ? SIL.Motif.Contract.Query.Readings.MorphKinds.Stem : "affix")))]);
        // The stem analysis of the word is Msas[5]; the first form is Msas[0]+Msas[1] after it, the second Msas[2].
        var word = new[] { Reading(project.Msas[5], project.Msas[0], project.Msas[1]), Reading(project.Msas[5], project.Msas[2]) };

        var uncarried = GuidePatternMatcher.Build(cache, GuideLinkIndex.Build(cache));
        Assert.Equal((1, 1), (uncarried.Total, uncarried.Counting));
        Assert.Empty(uncarried.Cover(word));

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            ((IMoStemMsa)cache.ServiceLocator.ObjectRepository.GetObject(CanonicalId.TryParse(project.Msas[5], out var id) ? id.ToGuid() : Guid.Empty)).PartOfSpeechRA =
                (IPartOfSpeech)cache.ServiceLocator.ObjectRepository.GetObject(CanonicalId.TryParse(project.Pos, out var category) ? category.ToGuid() : Guid.Empty));
        var carried = GuidePatternMatcher.Build(cache, GuideLinkIndex.Build(cache));
        var covering = Assert.Single(carried.Cover(word));
        Assert.Equal(CanonicalId.FromGuid(covering.Id).Value, Guide(project.Path, select: "id,pattern-count,+patterns")["rows"]!.AsArray().Single()!["patterns"]!.AsArray().Single()!["id"]!.GetValue<string>());
        Assert.Empty(carried.Cover([word[0]]));
    }

    [Fact]
    public void TheDoubledWordStatisticsReadOnlyTheBaselinesAppliedPatternsAndAPersonsDisapproval()
    {
        var project = ProjectWithOnePattern();
        // A second pattern is staged and never applied: the Baseline's Guide does not hold it, so it cannot count.
        Assert.True(Add(project, "GDR-2", project.Msas[3], project.Msas[4]).Succeeded);
        var scratch = Directory.CreateTempSubdirectory("motif-dupl-").FullName;
        SIL.Motif.Commands.Grammar.PatternRead? read = null;
        IReadOnlySet<string>? disapproved = null;
        var outcome = SIL.Motif.Commands.ProjectStoreCommand.Run<string>(project.Path, SIL.Motif.Host.MotifProductVersion.CurrentText, (database, located) =>
        {
            new SIL.Motif.Worker.Baselines.BaselineRepository(database).Record(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(located),
                new SIL.Motif.Worker.Baselines.BaselinePublication(scratch, project.Path,
                    new SIL.Motif.Contract.Baselines.BaselineToken("project", "sha256:" + new string('c', 64), "test", "2026-01-01T00:00:00Z", "sha256:" + new string('c', 64))),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, SIL.Motif.Tests.TestFixtures.TestTextWords.Empty);
            new SIL.Motif.Worker.Store.CorpusWordOpinionRepository(database).Record(
                [new SIL.Motif.Worker.Store.CorpusWordOpinion("kitu", "kitu", System.Text.Json.JsonSerializer.Serialize(new SIL.Motif.Contract.HandAnalysis.ReadingSignature([])),
                    SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "disapprove", null, "p1", null),
                 new SIL.Motif.Worker.Store.CorpusWordOpinion("objected", "objected", System.Text.Json.JsonSerializer.Serialize(new SIL.Motif.Contract.HandAnalysis.ReadingSignature([])),
                    SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", null, "p2", null)], DateTime.UtcNow);
            read = SIL.Motif.Commands.Grammar.PatternRead.Read(database, located);
            disapproved = read.DisapprovedOf!(["kitu", "objected", "other"]);
            return SIL.Motif.Contract.Commands.CommandOutcome<string>.Success("");
        });
        try { Directory.Delete(scratch, true); } catch (IOException) { }

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(read!.Unavailable);
        Assert.Equal(1, read.Matcher!.Counting);
        Assert.Single(read.Patterns);
        Assert.Equal(["kitu", "objected"], disapproved!.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheGuideAnswerHeaderCountsPatternsByStateWhenAPatternColumnIsSelected()
    {
        var project = ProjectWithOnePattern();
        var header = Guide(project.Path, select: "id,pattern-count")["patterns"]!.AsObject();
        Assert.Equal(1, header["total"]!.GetValue<int>());
        Assert.Equal(1, header["counting"]!.GetValue<int>());
        Assert.Equal(1, header["ok"]!.GetValue<int>());
        Assert.Equal(0, header["retired"]!.GetValue<int>());
        Assert.Null(Guide(project.Path, select: "id,number")["patterns"]);
    }

    private static SIL.Motif.Contract.HandAnalysis.ReadingSignature Analysis(string msa) =>
        new([new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(CanonicalId.FromGuid(Guid.NewGuid()).Value, CanonicalId.FromGuid(Guid.NewGuid()).Value, [], SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Resolved, msa, CanonicalId.FromGuid(Guid.NewGuid()).Value, null, false, null, [])]);

    // The Baseline parsed the word the second way only; the Trial parses it both ways, so it is doubled.
    private static SIL.Motif.Contract.Review.ReadingDeltaForm Doubling(string word, string[] msas)
    {
        var single = Analysis(msas[2]);
        var pair = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([.. Analysis(msas[0]).Morphemes, .. Analysis(msas[1]).Morphemes]);
        return SIL.Motif.Contract.Review.ReadingDeltaBuilder.Compute([new SIL.Motif.Contract.Review.ReadingDeltaInput(word, word, false,
            [new SIL.Motif.Contract.Review.ReadingCopy(single.Id, single)],
            [new SIL.Motif.Contract.Review.ReadingCopy(single.Id, single), new SIL.Motif.Contract.Review.ReadingCopy(pair.Id, pair)])]).Single();
    }

    // #1456: a person's disapproved reading keeps a pattern-fitting doubled word flagged.
    [Fact]
    public void ADoubledWordFittingAnApprovedPatternInTheBaselineIsExcusedUnlessAPersonDisapprovedAnAnalysisOfItEvenUnderAnotherCase()
    {
        var project = ProjectWithOnePattern();
        var words = new[] { "wazi", "kitu", "Kitabu" };
        var result = ProjectStoreCommand.Run<SIL.Motif.Commands.Review.AmbiguityPatternCover.Marked>(project.Path, MotifProductVersion.CurrentText, (database, located) =>
        {
            var key = ProjectWorkspaceKey.Compute(located);
            new BaselineRepository(database).Record(key, new BaselinePublication(Path.GetDirectoryName(project.Path)!, project.Path,
                    new SIL.Motif.Contract.Baselines.BaselineToken("project", "sha256:" + new string('c', 64), "test", "2026-01-01T00:00:00Z", "sha256:" + new string('c', 64))),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty);
            var signature = JsonSerializer.Serialize(new SIL.Motif.Contract.HandAnalysis.ReadingSignature([]));
            // A person disapproved an analysis of "kitu", and of the lower-case spelling of "Kitabu".
            new SIL.Motif.Worker.Store.CorpusWordOpinionRepository(database).Record(
                [new SIL.Motif.Worker.Store.CorpusWordOpinion("kitu", "kitu", signature, SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "disapprove", null, "p1", null),
                 new SIL.Motif.Worker.Store.CorpusWordOpinion("kitabu", "kitabu", signature, SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "disapprove", null, "p2", null)],
                DateTime.UtcNow);
            return CommandOutcome<SIL.Motif.Commands.Review.AmbiguityPatternCover.Marked>.Success(
                SIL.Motif.Commands.Review.AmbiguityPatternCover.Mark(database, key, [.. words.Select(word => Doubling(word, project.Msas))]));
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Null(result.Value!.Limitation);
        var covers = result.Value.Forms.ToDictionary(form => form.Word, form => form.Pattern);
        Assert.True(covers["wazi"]!.Accepts);
        Assert.True(covers["kitu"]!.Disapproved);
        Assert.False(covers["kitu"]!.Accepts);
        Assert.True(covers["Kitabu"]!.Disapproved);
    }

    // #1537: the assistant's Objection stops a pattern excusing a doubled word like a person's Disapproved.
    [Fact]
    public void ADoubledWordFittingAnApprovedPatternInTheBaselineIsExcusedUnlessTheAssistantObjectedToAnAnalysisOfItEvenUnderAnotherCase()
    {
        var project = ProjectWithOnePattern();
        var words = new[] { "wazi", "kitu", "Kitabu" };
        var result = ProjectStoreCommand.Run<SIL.Motif.Commands.Review.AmbiguityPatternCover.Marked>(project.Path, MotifProductVersion.CurrentText, (database, located) =>
        {
            var key = ProjectWorkspaceKey.Compute(located);
            new BaselineRepository(database).Record(key, new BaselinePublication(Path.GetDirectoryName(project.Path)!, project.Path,
                    new SIL.Motif.Contract.Baselines.BaselineToken("project", "sha256:" + new string('c', 64), "test", "2026-01-01T00:00:00Z", "sha256:" + new string('c', 64))),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty);
            var signature = JsonSerializer.Serialize(new SIL.Motif.Contract.HandAnalysis.ReadingSignature([]));
            // The assistant objected to an analysis of "kitu", and of the lower-case spelling of "Kitabu".
            new SIL.Motif.Worker.Store.CorpusWordOpinionRepository(database).Record(
                [new SIL.Motif.Worker.Store.CorpusWordOpinion("kitu", "kitu", signature, SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", null, "p1", null),
                 new SIL.Motif.Worker.Store.CorpusWordOpinion("kitabu", "kitabu", signature, SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", null, "p2", null)],
                DateTime.UtcNow);
            return CommandOutcome<SIL.Motif.Commands.Review.AmbiguityPatternCover.Marked>.Success(
                SIL.Motif.Commands.Review.AmbiguityPatternCover.Mark(database, key, [.. words.Select(word => Doubling(word, project.Msas))]));
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Null(result.Value!.Limitation);
        var covers = result.Value.Forms.ToDictionary(form => form.Word, form => form.Pattern);
        Assert.True(covers["wazi"]!.Accepts);
        Assert.True(covers["kitu"]!.Disapproved);
        Assert.False(covers["kitu"]!.Accepts);
        Assert.True(covers["Kitabu"]!.Disapproved);
    }

    // #1537: the shared disapproval read over store rows and an applied FieldWorks evaluation.
    [Fact]
    public void TheSharedDisapprovalReadCountsAnObjectionOnlyWhereNoPersonApprovedThatReadingAndOnlyFromTheAssistant()
    {
        var project = Project();
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var id = SIL.Motif.Contract.Review.MotifAssistantAgent.IdentityOf(cache.LangProject.Guid, SIL.Motif.Contract.Review.MotifAssistantAgent.Name, SIL.Motif.Contract.Review.MotifAssistantAgent.Version);
                var assistant = cache.ServiceLocator.GetInstance<ICmAgentFactory>().Create(id);
                cache.LangProject.AnalyzingAgentsOC.Add(assistant);
                assistant.Human = false;
                var other = cache.ServiceLocator.GetInstance<ICmAgentFactory>().Create();
                cache.LangProject.AnalyzingAgentsOC.Add(other);
                other.Human = false;
                foreach (var (word, agent) in new[] { ("fwobjected", assistant), ("fwother", other) })
                {
                    var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(word, cache.DefaultVernWs));
                    var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().First(item => item.LexemeFormOA is not null && item.MorphoSyntaxAnalysesOC.Any());
                    var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                    analysis.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = entry.LexemeFormOA;
                    bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                    agent.SetEvaluation(analysis, SIL.LCModel.Opinions.disapproves);
                }
            });
            new FwDataProjectLoader().Save(cache);
        }
        var signature = JsonSerializer.Serialize(new SIL.Motif.Contract.HandAnalysis.ReadingSignature([]));
        var other2 = JsonSerializer.Serialize(Analysis(project.Msas[0]));
        IReadOnlySet<string>? read = null;
        var outcome = ProjectStoreCommand.Run<string>(project.Path, MotifProductVersion.CurrentText, (database, _) =>
        {
            CorpusWord("objected", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", signature);
            CorpusWord("overridden", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", signature);
            CorpusWord("overridden", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "approve", signature);
            CorpusWord("elsewhere", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", signature);
            CorpusWord("elsewhere", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "approve", other2);
            CorpusWord("blocked", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", signature);
            CorpusWord("blocked", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "approve", signature);
            CorpusWord("blocked", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "disapprove", signature);
            CorpusWord("assistantapproves", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "approve", signature);
            CorpusWord("lower", SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Assistant, "disapprove", signature);
            read = SIL.Motif.Commands.Review.AmbiguityPatternCover.DisapprovedWords(database,
                ["objected", "overridden", "elsewhere", "blocked", "assistantapproves", "Lower", "fwobjected", "fwother", "nothing"]);
            return CommandOutcome<string>.Success("");

            void CorpusWord(string word, string agent, string decision, string sig) =>
                new SIL.Motif.Worker.Store.CorpusWordOpinionRepository(database).Record(
                    [new SIL.Motif.Worker.Store.CorpusWordOpinion(word, word, sig, agent, decision, null, "p-" + word + agent + decision, null)], DateTime.UtcNow);
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(new[] { "Lower", "blocked", "elsewhere", "fwobjected", "objected" }, read!.Order(StringComparer.Ordinal));
    }
}
