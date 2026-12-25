using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Commands;

/// <summary>What the split SourceApprovalTests classes share; it holds no test.</summary>
public abstract class SourceApprovalTestBase(PristineProjectFixture pristine, SourceApprovalTestBase.WorldTemplate template) : IDisposable
{
    protected readonly ConcurrentBag<TestTempDirectory> _folders = [];

    /// <summary>Pre-built default World snapshots (with and without analyses) restored per test to avoid rebuilding LcmCache and SourceAdd Apply.</summary>
    public sealed class WorldTemplate : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string? _root;
        private World? _withAnalysesMeta;
        private string? _withAnalysesSnapshot;
        private string? _withAnalysesWork;
        private World? _withoutAnalysesMeta;
        private string? _withoutAnalysesSnapshot;
        private string? _withoutAnalysesWork;

        public WorldTemplate(PristineProjectFixture pristine)
        {
            try
            {
                _pristine = pristine;
                _root = MachineScope.UniqueScratch("motif-source-approval-template-");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal World Restore(bool analyses)
        {
            ref var meta = ref (analyses ? ref _withAnalysesMeta : ref _withoutAnalysesMeta);
            ref var snapshot = ref (analyses ? ref _withAnalysesSnapshot : ref _withoutAnalysesSnapshot);
            ref var work = ref (analyses ? ref _withAnalysesWork : ref _withoutAnalysesWork);
            if (snapshot is null)
            {
                var kind = analyses ? "with-analyses" : "without-analyses";
                work = Path.Combine(_root!, kind + "-work");
                snapshot = Path.Combine(_root!, kind + "-snapshot");
                try
                {
                    meta = BuildInto(work, analyses);
                    SnapshotDirectoryAtomic(work, meta.Path, snapshot);
                }
                catch
                {
                    TryDeleteDirectory(work);
                    TryDeleteDirectory(snapshot);
                    meta = null;
                    snapshot = null;
                    work = null;
                    throw;
                }
            }
            else
            {
                RestoreDirectory(snapshot, work!);
            }
            // Keep WEB mapped in the active UserDataHome across private-profile tests.
            var key = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(
                meta!.Path, Path.GetFileNameWithoutExtension(meta.Path)));
            ScriptureLocalStore.ForInstallation().SetSourcePath(key, "WEB", meta.Folder);
            return meta;
        }

        private World BuildInto(string dir, bool analyses)
        {
            QuiesceDatabasesUnder(dir);
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);
            CanonicalId lampA = default, lampB = default, keeps = default, lampWordform = default;
            string copiedSource;
            using (var cache = _pristine.NewScratch())
            {
                var ws = cache.DefaultVernWs;
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_pristine.Seed.FirstEntryId);
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    IWfiAnalysis Analysis(string text, bool withBundle)
                    {
                        var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(text, ws));
                        if (text == "lamp") lampWordform = CanonicalId.FromGuid(wordform.Guid);
                        if (!analyses && text == "lamp") return null!;
                        var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                        wordform.AnalysesOC.Add(analysis);
                        if (withBundle)
                        {
                            var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                            analysis.MorphBundlesOS.Add(bundle);
                            bundle.MorphRA = entry.LexemeFormOA;
                            bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                        }
                        return analysis;
                    }
                    var a = Analysis("lamp", true);
                    if (a is not null) lampA = CanonicalId.FromGuid(a.Guid);
                    var lamp = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().First(w => w.Guid == lampWordform.ToGuid());
                    if (analyses)
                    {
                        var b = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                        lamp.AnalysesOC.Add(b);
                        lampB = CanonicalId.FromGuid(b.Guid);
                    }
                    keeps = CanonicalId.FromGuid(Analysis("keeps", false).Guid);
                });
                new FwDataProjectLoader().SavePrivate(cache);
                copiedSource = Path.GetDirectoryName(cache.ProjectId.Path)!;
            }
            PristineProjectFixture.CopyFieldWorksProjectFiles(copiedSource, dir);
            var path = Path.Combine(dir, NewLangProjFixture.ProjectName + ".fwdata");
            Capture(path);
            var folder = Path.Combine(dir, "paratext");
            WriteParatextFiles(folder, null);
            var added = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Test", "English", "MAT", Folder: folder), TestActors.Person);
            Assert.True(added.Succeeded, added.Refusal?.Message);
            Applied(path);
            var baselineHash = HashBytes(File.ReadAllBytes(path));
            return new(path, folder, lampA, lampB, keeps, lampWordform,
                new Dictionary<string, CanonicalId>(StringComparer.Ordinal), baselineHash);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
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
            var workStorePath = StorePathFor(workFwDataPath);
            var workDatabases = CollectDatabasesUnder(workDir, workStorePath);
            QuiesceDatabasesUnder(workDir);
            TryQuiesceStore(workStorePath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var db in workDatabases)
                TryDeleteOrphanSidecars(db);
            CopyDirectory(snapshotDir, workDir);
        }

        public void Dispose()
        {
            if (_root is not null)
                TryDeleteDirectory(_root);
        }
    }

    private static string HashBytes(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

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

    internal static string StorePathFor(string fwDataPath)
    {
        var full = Path.GetFullPath(fwDataPath);
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
        return ProjectDatabaseCatalog.DatabasePathFor(project);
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
        var dbs = CollectDatabasesUnder(root, extraStorePath);
        foreach (var db in dbs)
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

    private static void TryDeleteDirectory(string path)
    {
        QuiesceDatabasesUnder(path);
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        foreach (var folder in _folders)
        {
            QuiesceDatabasesUnder(folder.FullName);
            folder.Dispose();
        }
    }

    /// <summary>A disposable project copy seeded with one Paratext Source and its wordforms.</summary>
    public sealed record World(string Path, string Folder, CanonicalId LampA, CanonicalId LampB, CanonicalId Keeps, CanonicalId LampWordform,
        IReadOnlyDictionary<string, CanonicalId> Extras, string? BaselineHash = null);

    protected static string Repeated(string word, int chapters, int verses, int words)
    {
        var usfm = new StringBuilder("\\id MAT Invented\n\\h MAT\n");
        for (var chapter = 1; chapter <= chapters; chapter++)
        {
            usfm.Append($"\\c {chapter}\n\\p\n");
            for (var verse = 1; verse <= verses; verse++) usfm.Append($"\\v {verse} ").AppendJoin(' ', Enumerable.Repeat(word, words)).Append('\n');
        }
        return usfm.ToString();
    }

    // form is the word that has analyses A and B; each of extras gets a wordform with one analysis.
    protected World World_(bool analyses = true, string? usfm = null, string form = "lamp", string[]? extras = null)
    {
        if (usfm is null && form == "lamp" && extras is null)
            return template.Restore(analyses);

        CanonicalId lampA = default, lampB = default, keeps = default, lampWordform = default;
        var extra = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
        var projectDir = TestTempDirectory.Create("source-approval-project-");
        _folders.Add(projectDir);
        string copiedSource;
        using (var cache = pristine.NewScratch())
        {
            var ws = cache.DefaultVernWs;
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                IWfiAnalysis Analysis(string text, bool withBundle)
                {
                    var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(text, ws));
                    if (text == form) lampWordform = CanonicalId.FromGuid(wordform.Guid);
                    if (!analyses && text == form) return null!;
                    var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    if (withBundle)
                    {
                        var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                        analysis.MorphBundlesOS.Add(bundle);
                        bundle.MorphRA = entry.LexemeFormOA;
                        bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                    }
                    return analysis;
                }
                var a = Analysis(form, true);
                if (a is not null) lampA = CanonicalId.FromGuid(a.Guid);
                var lamp = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().First(w => w.Guid == lampWordform.ToGuid());
                if (analyses)
                {
                    var b = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    lamp.AnalysesOC.Add(b);
                    lampB = CanonicalId.FromGuid(b.Guid);
                }
                keeps = CanonicalId.FromGuid(Analysis("keeps", false).Guid);
                foreach (var text in extras ?? []) extra[text] = CanonicalId.FromGuid(Analysis(text, false).Guid);
            });
            new FwDataProjectLoader().SavePrivate(cache);
            copiedSource = Path.GetDirectoryName(cache.ProjectId.Path)!;
        }
        PristineProjectFixture.CopyFieldWorksProjectFiles(copiedSource, projectDir.FullName);
        var path = Path.Combine(projectDir.FullName, NewLangProjFixture.ProjectName + ".fwdata");
        Capture(path);
        var folder = Paratext(usfm);
        var added = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Test", "English", "MAT", Folder: folder), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Applied(path);
        return new(path, folder, lampA, lampB, keeps, lampWordform, extra);
    }

    protected string Paratext(string? text = null)
    {
        var owned = TestTempDirectory.Create("source-approval-");
        _folders.Add(owned);
        var folder = owned.FullName;
        WriteParatextFiles(folder, text);
        return folder;
    }

    private static void WriteParatextFiles(string folder, string? text)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Settings.xml"), """
            <ScriptureText>
              <StyleSheet>usfm.sty</StyleSheet>
              <Language>Invented</Language>
              <BiblicalTermsListSetting>Major::BiblicalTerms.xml</BiblicalTermsListSetting>
              <Encoding>65001</Encoding>
              <Name>TINY</Name>
              <Guid>00000000000000000000000000000000000000ab</Guid>
              <FullName>Tiny invented test project</FullName>
              <FileNameBookNameForm>41MAT</FileNameBookNameForm>
              <FileNamePrePart />
              <FileNamePostPart>.SFM</FileNamePostPart>
              <Versification>4</Versification>
            </ScriptureText>
            """, new UTF8Encoding(false));
        var usfm = new StringBuilder("\\id MAT Invented\n\\h MAT\n");
        for (var chapter = 1; chapter <= 3; chapter++)
        {
            usfm.Append($"\\c {chapter}\n\\p\n");
            for (var verse = 1; verse <= 2; verse++)
                usfm.Append($"\\v {verse} The lamp MAT {chapter} keeps watch over verse {verse}.\n");
        }
        File.WriteAllText(Path.Combine(folder, "41MAT.SFM"), text ?? usfm.ToString(), new UTF8Encoding(false));
    }

    // The reading of analysis A: the seed's first entry, which World_ builds A from.
    protected string Reading(string path)
    {
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        return JsonSerializer.Serialize(new ParseAnalysis([new(entry.LexemeFormOA!.Guid.ToString("D"),
            entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D"), null, null)]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    protected static SourceApprovalStageResponse Stage(World world, string anchor, CanonicalId analysis, bool bulk = false)
    {
        var staged = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", anchor,
            Analysis: analysis.Value, Bulk: bulk), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Code + ": " + staged.Refusal?.Message);
        return staged.Value!;
    }

    protected static IReadOnlyList<OccurrenceApproval> Approvals(World world)
    {
        using var cache = new FwDataProjectLoader().LoadCache(world.Path);
        return Approvals(cache, world.Folder);
    }

    protected static IReadOnlyList<OccurrenceApproval> Approvals(LcmCache cache, string folder)
    {
        var passages = ParatextPassages.Read(folder).ToDictionary(passage => passage.Locator);
        return SourceApprovals.Read(cache, "WEB").SelectMany(pair => SourceApprovals.Evaluate(cache, pair.Value, passages[pair.Key]))
            .OrderBy(approval => approval.Anchor, StringComparer.Ordinal).ToArray();
    }

    protected static bool HasField(LcmCache cache)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        return metadata.GetFieldIds().Any(id => metadata.GetFieldName(id) == ScriptureApprovalFields.ApprovalsField);
    }

    protected static Opinions Opinion(string path, CanonicalId analysis)
    {
        using var cache = new FwDataProjectLoader().LoadCache(path);
        return Opinion(cache, analysis);
    }

    protected static Opinions Opinion(LcmCache cache, CanonicalId analysis) =>
        ((IWfiAnalysis)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(analysis.ToGuid()))
            .GetAgentOpinion(cache.LangProject.DefaultUserAgent);

    protected static void SetOpinion(string path, CanonicalId analysis, Opinions opinion)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.LangProject.DefaultUserAgent.SetEvaluation(
            (IWfiAnalysis)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(analysis.ToGuid()), opinion));
        new FwDataProjectLoader().Save(cache);
        Capture(path);
    }

    protected static int Analyses(string path, CanonicalId wordform)
    {
        using var cache = new FwDataProjectLoader().LoadCache(path);
        return ((IWfiWordform)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(wordform.ToGuid())).AnalysesOC.Count;
    }

    protected static PendingChangesSnapshot Pending(string path)
    {
        var loaded = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        return loaded.Value!;
    }

    // Every possibility whose approvals field holds text, wherever it is stored.
    protected static IEnumerable<ICmPossibility> ApprovalItems(LcmCache cache)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var flid = metadata.GetFieldIds().FirstOrDefault(id => metadata.GetFieldName(id) == ScriptureApprovalFields.ApprovalsField);
        return flid == 0 ? [] : cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Where(item => cache.DomainDataByFlid.get_StringProp(item.Hvo, flid)?.Length > 0).ToArray();
    }

    protected static HashSet<Guid> ApprovalItemGuids(string path) => XDocument.Load(path).Root!.Elements("rt")
        .Where(rt => rt.Elements("Custom").Any(custom => (string?)custom.Attribute("name") == ScriptureApprovalFields.ApprovalsField))
        .Select(rt => Guid.Parse((string)rt.Attribute("guid")!)).ToHashSet();

    // Makes the installation's approvals of the Passage unreadable.
    protected static void Corrupt(string path, string passage, Guid installation)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease);
        var flid = FieldId(cache);
        var item = ApprovalItems(cache).Single(each => ScriptureApprovalFields.TryRead(cache, each, flid, out _) is { } blob &&
            blob.Passage == passage && blob.Installation == installation);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.DomainDataByFlid.SetString(
            item.Hvo, flid, TsStringUtils.MakeString("this is not an approvals document", cache.DefaultAnalWs)));
        new FwDataProjectLoader().Save(cache);
    }

    protected static void WithoutObject(string path, Guid guid)
    {
        var document = XDocument.Load(path);
        var id = guid.ToString("D");
        document.Root!.Elements("rt").Where(rt => string.Equals((string?)rt.Attribute("guid"), id, StringComparison.OrdinalIgnoreCase)).Remove();
        document.Descendants("objsur").Where(sur => string.Equals((string?)sur.Attribute("guid"), id, StringComparison.OrdinalIgnoreCase)).Remove();
        document.Save(path);
    }

    protected static void WithoutApprovalsField(string path)
    {
        var document = XDocument.Load(path);
        document.Descendants().Where(element => element.Name.LocalName is "CustomField" or "Custom" &&
            (string?)element.Attribute("name") == ScriptureApprovalFields.ApprovalsField).Remove();
        document.Save(path);
    }

    protected static string? ProgressRefusal(World world)
    {
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);
        return SourceProgressQuery.Query(world.Path, "WEB").Refusal?.Code;
    }

    protected static (int? Approved, string State) Progress(World world)
    {
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);
        var progress = SourceProgressQuery.Query(world.Path, "WEB");
        Assert.True(progress.Succeeded, progress.Refusal?.Message);
        return (progress.Value!.ApprovedPlaces, progress.Value.ApprovedState);
    }

    // Two Motif installations on copies of one project, merged as Send/Receive merges them.
    protected sealed class TwoInstallations
    {
        private readonly World _world;
        private readonly string _theirsHome;
        private readonly string _snapshotRoot;
        private readonly InstallationMachine? _theirMachine;
        private readonly Dictionary<string, string> _snapshots = new(StringComparer.Ordinal);
        private string? _lastCapturedHash;

        public TwoInstallations(World world, Guid? copiedId = null, string? copiedIdFile = null, InstallationMachine? theirMachine = null)
        {
            _theirMachine = theirMachine;
            _world = world;
            var dir = Path.GetDirectoryName(world.Path)!;
            _theirsHome = Path.Combine(dir, "theirs-local-" + Guid.NewGuid().ToString("N")[..8]);
            _snapshotRoot = Path.Combine(dir, "side-snapshots-" + Guid.NewGuid().ToString("N")[..8]);
            var theirsLocal = MotifDataPaths.ScriptureLocalIn(_theirsHome);
            Directory.CreateDirectory(Path.GetDirectoryName(theirsLocal)!);
            // The other installation has the same Source folder but its own local file.
            File.Copy(ScriptureLocalStore.ForInstallation().FilePath, theirsLocal);
            if (copiedId is { } copied)
                File.WriteAllText(MotifDataPaths.InstallationIdBeside(theirsLocal), copied.ToString("D") + "\n");
            if (copiedIdFile is not null) File.Copy(copiedIdFile, MotifDataPaths.InstallationIdBeside(theirsLocal));
            if (world.BaselineHash is { } baselineHash &&
                HashBytes(File.ReadAllBytes(world.Path)) == baselineHash)
                _lastCapturedHash = baselineHash;
        }

        public Guid TheirsId
        {
            get
            {
                var id = Guid.Empty;
                AsTheirs(() => id = ScriptureLocalStore.ForInstallation().InstallationId());
                return id;
            }
        }

        public void AsTheirs(Action action)
        {
            using var machine = _theirMachine is null ? null : InstallationMachine.Use(_theirMachine);
            using (MotifSettings.Push((MotifSettings.UserDataHome, _theirsHome)))
                action();
        }

        public string Side(byte[] start, string name, Action work)
        {
            var hash = HashBytes(start);
            if (_snapshots.TryGetValue(hash, out var snapshotDir))
            {
                RestoreState(snapshotDir);
            }
            else
            {
                if (_lastCapturedHash != hash)
                {
                    File.WriteAllBytes(_world.Path, start);
                    Capture(_world.Path);
                }
                _snapshots[hash] = SnapshotState(hash);
            }
            _lastCapturedHash = null;
            work();
            Applied(_world.Path);
            var copy = Path.Combine(Path.GetDirectoryName(_world.Path)!, name + ".fwdata");
            File.Copy(_world.Path, copy, overwrite: true);
            return copy;
        }

        public string Merge(byte[] start, string ours, string theirs)
        {
            var ancestor = Path.Combine(Path.GetDirectoryName(_world.Path)!, "ancestor.fwdata");
            File.WriteAllBytes(ancestor, start);
            var clashes = MergeByGuid(ancestor, ours, theirs, _world.Path);
            Assert.DoesNotContain(clashes, clash => ApprovalItemGuids(_world.Path).Contains(Guid.Parse(clash.Guid)));
            Capture(_world.Path);
            _lastCapturedHash = HashBytes(File.ReadAllBytes(_world.Path));
            return _world.Path;
        }

        private string SnapshotState(string hash)
        {
            var targetDir = Path.Combine(_snapshotRoot, hash);
            var stagingDir = targetDir + ".staging";
            var storePath = StorePathFor(_world.Path);
            var rootDir = Root(_world.Path);
            CheckpointDatabasesUnder(rootDir, storePath);
            QuiesceDatabasesUnder(stagingDir);
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                Directory.CreateDirectory(stagingDir);
                var snappedFwData = Path.Combine(stagingDir, "project.fwdata");
                File.Copy(_world.Path, snappedFwData, overwrite: true);
                File.SetLastWriteTimeUtc(snappedFwData, File.GetLastWriteTimeUtc(_world.Path));
                if (File.Exists(storePath))
                    File.Copy(storePath, Path.Combine(stagingDir, "store.motif.db"), overwrite: true);
                if (Directory.Exists(rootDir))
                    CopyDirectory(rootDir, Path.Combine(stagingDir, "root"));
                QuiesceDatabasesUnder(targetDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
                return targetDir;
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private void RestoreState(string snapshotDir)
        {
            var storePath = StorePathFor(_world.Path);
            var rootDir = Root(_world.Path);
            var databases = CollectDatabasesUnder(rootDir, storePath);
            QuiesceDatabasesUnder(rootDir);
            TryQuiesceStore(storePath);
            if (File.Exists(storePath))
                File.Delete(storePath);
            if (Directory.Exists(rootDir))
                Directory.Delete(rootDir, recursive: true);
            foreach (var db in databases)
                TryDeleteOrphanSidecars(db);
            var snappedFwData = Path.Combine(snapshotDir, "project.fwdata");
            File.Copy(snappedFwData, _world.Path, overwrite: true);
            File.SetLastWriteTimeUtc(_world.Path, File.GetLastWriteTimeUtc(snappedFwData));
            var snappedStore = Path.Combine(snapshotDir, "store.motif.db");
            if (File.Exists(snappedStore))
                File.Copy(snappedStore, storePath, overwrite: true);
            var snappedRoot = Path.Combine(snapshotDir, "root");
            if (Directory.Exists(snappedRoot))
                CopyDirectory(snappedRoot, rootDir);
        }
    }

    protected sealed record Clash(string Guid, string Property);

    // A three-way merge by object Guid, as Chorus merges fwdata (FLEx Bridge FieldWorksMergeServices).
    protected static IReadOnlyList<Clash> MergeByGuid(string ancestorPath, string oursPath, string theirsPath, string resultPath)
    {
        var ancestor = XDocument.Load(ancestorPath).Root!.Elements("rt")
            .ToDictionary(rt => (string)rt.Attribute("guid")!, StringComparer.OrdinalIgnoreCase);
        var ours = XDocument.Load(oursPath);
        var theirs = XDocument.Load(theirsPath);
        var clashes = new List<Clash>();
        var root = ours.Root!;
        var fields = root.Element("AdditionalFields");
        foreach (var field in theirs.Root!.Element("AdditionalFields")?.Elements() ?? [])
            if (fields is not null && !fields.Elements().Any(each =>
                    (string?)each.Attribute("class") == (string?)field.Attribute("class") && (string?)each.Attribute("name") == (string?)field.Attribute("name")))
                fields.Add(new XElement(field));
        var byGuid = root.Elements("rt").ToDictionary(rt => (string)rt.Attribute("guid")!, StringComparer.OrdinalIgnoreCase);
        static string Key(XElement property) => property.Name.LocalName + "|" + (string?)property.Attribute("name");
        static XElement? Property(XElement? rt, string key) => rt?.Elements().FirstOrDefault(each => Key(each) == key);
        static bool Same(XElement? left, XElement? right) => left is null ? right is null : right is not null && XNode.DeepEquals(left, right);
        foreach (var other in theirs.Root.Elements("rt"))
        {
            var guid = (string)other.Attribute("guid")!;
            ancestor.TryGetValue(guid, out var old);
            if (!byGuid.TryGetValue(guid, out var mine))
            {
                if (old is null) root.Add(new XElement(other));
                continue;
            }
            if (XNode.DeepEquals(mine, other)) continue;
            foreach (var key in mine.Elements().Concat(other.Elements()).Select(Key).Distinct().ToArray())
            {
                var (m, t, b) = (Property(mine, key), Property(other, key), Property(old, key));
                if (Same(m, t) || Same(t, b)) continue;
                if (Same(m, b))
                {
                    m?.Remove();
                    if (t is not null) mine.Add(new XElement(t));
                    continue;
                }
                if (m is not null && t is not null && t.Elements().Any() &&
                    t.Elements().All(child => child.Name == "objsur") && m.Elements().All(child => child.Name == "objsur"))
                {
                    var held = m.Elements().Select(child => (string)child.Attribute("guid")!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var child in t.Elements().Where(child => !held.Contains((string)child.Attribute("guid")!)))
                        m.Add(new XElement(child));
                    continue;
                }
                // DateModified takes the merge time and DateCreated is immutable, so neither is a clash in Chorus.
                if (key is not ("DateModified|" or "DateCreated|")) clashes.Add(new(guid, key));
            }
        }
        ours.Save(resultPath);
        return clashes;
    }

    protected static int FieldId(LcmCache cache)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        return metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == ScriptureApprovalFields.ApprovalsField);
    }

    protected static void Capture(string path)
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Code + ": " + captured.Refusal?.Message);
    }

    protected static void Applied(string path)
    {
        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied, applied.Value.Summary);
    }

    protected static CommandOutcome<ApplyPendingResult> Apply(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(Root(path)));
        CommandOutcome<ApplyPendingResult> applied;
        try
        {
            applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (applied.Succeeded && applied.Value!.Applied)
            Capture(path);
        return applied;
    }

    protected static string Root(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "source-approval-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
