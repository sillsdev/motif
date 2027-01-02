using System.IO.Pipelines;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Platform;
using SIL.Motif.Mcp;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Retirement;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class McpRoundTripTests(
    PristineProjectFixture pristine, McpRoundTripTests.SeededWalkthroughFixture seeded)
    : IClassFixture<McpRoundTripTests.SeededWalkthroughFixture>
{
    public sealed class SeededWalkthroughFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("SIL.Motif.McpShared-");
        private readonly string _templateSnapshotDir;
        private readonly string _baselineWorkDir;
        private readonly string _baselineSnapshotDir;
        private readonly string _corpusWorkDir;
        private readonly string _corpusSnapshotDir;
        private readonly SemaphoreSlim _sessionGate = new(1, 1);
        private readonly Dictionary<string, Session> _sharedServers = new(StringComparer.Ordinal);
        private WalkthroughProject? _template;
        private bool _baselineBuilt;
        private bool _corpusBuilt;
        private CopiedWalkthroughProject? _readOnlyBaselineProject;
        private Session? _readOnlyBaselineSession;
        private CopiedWalkthroughProject? _readOnlyNoBaselineProject;
        private Session? _readOnlyNoBaselineSession;
        private int _nextCopyIndex;

        public SeededProject Seed => _template!.Seed;
        public SeededText Text => _template!.Text;
        public Guid FirstMsaId => _template!.FirstMsaId;
        public Guid TextId => _template!.TextId;
        public string DefaultVernWs { get; private set; } = "";
        public string FirstCitationForm { get; private set; } = "";
        public string FirstGloss { get; private set; } = "";
        public Guid PhonemeMGuid { get; private set; }
        public string PhonemeMId { get; private set; } = "";
        public string PhonemeNId { get; private set; } = "";
        public int PhonemeCount { get; private set; }

        public SeededWalkthroughFixture()
        {
            _templateSnapshotDir = Path.Combine(_root, "template-snapshot");
            _baselineWorkDir = Path.Combine(_root, "baseline-work");
            _baselineSnapshotDir = Path.Combine(_root, "baseline-snapshot");
            _corpusWorkDir = Path.Combine(_root, "corpus-work");
            _corpusSnapshotDir = Path.Combine(_root, "corpus-snapshot");
        }

        private void EnsureTemplate(PristineProjectFixture pristine)
        {
            if (_template is not null) return;
            var template = new WalkthroughProject(pristine, configure: (cache, seed, _) =>
            {
                SeededGdrs.Seed(cache);
                DefaultVernWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
                FirstCitationForm = entry.CitationForm.get_String(cache.DefaultVernWs).Text ?? "";
                var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(seed.FirstSenseId);
                FirstGloss = sense.Gloss.get_String(cache.DefaultAnalWs).Text ?? "";
            });
            try
            {
                using (var cache = new FwDataProjectLoader().LoadScratchCopy(template.FwDataPath))
                {
                    var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0];
                    IPhPhoneme Find(string letter) => set.PhonemesOC.Single(item => item.CodesOS.Any(code =>
                        code.Representation.get_String(cache.DefaultVernWs)?.Text == letter));
                    PhonemeMGuid = Find("m").Guid;
                    PhonemeMId = CanonicalId.FromGuid(PhonemeMGuid).Value;
                    PhonemeNId = CanonicalId.FromGuid(Find("n").Guid).Value;
                    PhonemeCount = set.PhonemesOC.Count;
                }
                var sourceDir = Path.GetDirectoryName(template.FwDataPath)!;
                SnapshotDirectoryAtomic(sourceDir, _templateSnapshotDir, checkpoint: false);
                _template = template;
            }
            catch
            {
                TryDeleteDirectory(_templateSnapshotDir);
                template.Dispose();
                throw;
            }
        }

        internal async Task<(CopiedWalkthroughProject Project, Session Session)> GetReadOnlyBaselineAsync(
            PristineProjectFixture pristine)
        {
            await _sessionGate.WaitAsync();
            try
            {
                if (_readOnlyBaselineSession is null)
                {
                    _readOnlyBaselineProject = CopyProject(pristine);
                    var captured = BaselineCaptureCommand.Capture(
                        new BaselineCaptureRequest(_readOnlyBaselineProject.FwDataPath, NoBackground: true),
                        _readOnlyBaselineProject.ManagedRoot);
                    Assert.True(captured.Succeeded, captured.Refusal?.Message);
                    _readOnlyBaselineSession = await Session.StartAsync(
                        _readOnlyBaselineProject.FwDataPath, new McpLaunchOptions(Profile: "full"));
                }
                return (_readOnlyBaselineProject!, _readOnlyBaselineSession);
            }
            finally
            {
                _sessionGate.Release();
            }
        }

        internal async Task<(CopiedWalkthroughProject Project, Session Session)> GetReadOnlyNoBaselineAsync(
            PristineProjectFixture pristine)
        {
            await _sessionGate.WaitAsync();
            try
            {
                if (_readOnlyNoBaselineSession is null)
                {
                    _readOnlyNoBaselineProject = CopyProject(pristine);
                    _readOnlyNoBaselineSession = await Session.StartAsync(
                        _readOnlyNoBaselineProject.FwDataPath, new McpLaunchOptions(Profile: "full"));
                }
                return (_readOnlyNoBaselineProject!, _readOnlyNoBaselineSession);
            }
            finally
            {
                _sessionGate.Release();
            }
        }

        public CopiedWalkthroughProject CopyProject(PristineProjectFixture pristine)
        {
            EnsureTemplate(pristine);
            var root = Path.Combine(_root, "copy-" + _nextCopyIndex++);
            var projectDir = Path.Combine(root, "project");
            var managedRoot = Path.Combine(root, "managed");
            Directory.CreateDirectory(managedRoot);
            CopyDirectory(_templateSnapshotDir, projectDir);
            var fwDataPath = Path.Combine(projectDir, Path.GetFileName(_template!.FwDataPath));
            return new CopiedWalkthroughProject(
                root, fwDataPath, managedRoot, Seed, Text, FirstMsaId, TextId, ownsRoot: true);
        }

        public CopiedWalkthroughProject RestoreBaselineProject(PristineProjectFixture pristine)
        {
            EnsureTemplate(pristine);
            if (!_baselineBuilt)
            {
                try
                {
                    if (Directory.Exists(_baselineWorkDir)) Directory.Delete(_baselineWorkDir, recursive: true);
                    var projectDir = Path.Combine(_baselineWorkDir, "project");
                    var managedRoot = Path.Combine(_baselineWorkDir, "managed");
                    Directory.CreateDirectory(managedRoot);
                    CopyDirectory(_templateSnapshotDir, projectDir);
                    var fwDataPath = Path.Combine(projectDir, Path.GetFileName(_template!.FwDataPath));
                    var captured = BaselineCaptureCommand.Capture(
                        new BaselineCaptureRequest(fwDataPath, NoBackground: true), managedRoot);
                    Assert.True(captured.Succeeded, captured.Refusal?.Message);
                    SnapshotDirectoryAtomic(_baselineWorkDir, _baselineSnapshotDir, checkpoint: true);
                    _baselineBuilt = true;
                }
                catch
                {
                    TryDeleteDirectory(_baselineSnapshotDir);
                    TryQuiesceAllDatabases(_baselineWorkDir);
                    TryDeleteDirectory(_baselineWorkDir);
                    throw;
                }
            }
            RestoreDirectory(_baselineSnapshotDir, _baselineWorkDir);
            return new CopiedWalkthroughProject(
                _baselineWorkDir,
                Path.Combine(_baselineWorkDir, "project", Path.GetFileName(_template!.FwDataPath)),
                Path.Combine(_baselineWorkDir, "managed"),
                Seed, Text, FirstMsaId, TextId, ownsRoot: false);
        }

        public CopiedWalkthroughProject RestoreCorpusBaselineProject(PristineProjectFixture pristine)
        {
            EnsureTemplate(pristine);
            var fwDataPath = Path.Combine(_corpusWorkDir, "project", Path.GetFileName(_template!.FwDataPath));
            if (!_corpusBuilt)
            {
                try
                {
                    if (Directory.Exists(_corpusWorkDir))
                    {
                        EvictAllProjects(_corpusWorkDir);
                        TryQuiesceAllDatabases(_corpusWorkDir);
                        Directory.Delete(_corpusWorkDir, recursive: true);
                    }
                    var projectDir = Path.Combine(_corpusWorkDir, "project");
                    var managedRoot = Path.Combine(_corpusWorkDir, "managed");
                    Directory.CreateDirectory(managedRoot);
                    CopyDirectory(_templateSnapshotDir, projectDir);
                    RegisterCorpus(fwDataPath);
                    var captured = BaselineCaptureCommand.Capture(
                        new BaselineCaptureRequest(fwDataPath, NoBackground: true), managedRoot);
                    Assert.True(captured.Succeeded, captured.Refusal?.Message);
                    SnapshotDirectoryAtomic(_corpusWorkDir, _corpusSnapshotDir, checkpoint: true);
                    _corpusBuilt = true;
                }
                catch
                {
                    SIL.Motif.Commands.Queries.TryWordSessions.Evict(fwDataPath);
                    TryDeleteDirectory(_corpusSnapshotDir);
                    TryQuiesceAllDatabases(_corpusWorkDir);
                    TryDeleteDirectory(_corpusWorkDir);
                    throw;
                }
            }
            SIL.Motif.Commands.Queries.TryWordSessions.Evict(fwDataPath);
            RestoreDirectory(_corpusSnapshotDir, _corpusWorkDir);
            return new CopiedWalkthroughProject(
                _corpusWorkDir, fwDataPath, Path.Combine(_corpusWorkDir, "managed"),
                Seed, Text, FirstMsaId, TextId, ownsRoot: false);
        }

        internal async Task<Session> BindSharedAsync(string projectPath, string? profile, bool openStore = true)
        {
            await _sessionGate.WaitAsync();
            try
            {
                var key = profile ?? "<default>";
                if (!_sharedServers.TryGetValue(key, out var server))
                {
                    server = await Session.StartServerAsync(new McpLaunchOptions(Profile: profile));
                    _sharedServers[key] = server;
                }
                return Session.Bind(server, projectPath, openStore);
            }
            finally
            {
                _sessionGate.Release();
            }
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string snapshotDir, bool checkpoint)
        {
            if (checkpoint) QuiesceAllDatabases(sourceDir, checkpoint: true);
            var staging = snapshotDir + ".staging";
            if (Directory.Exists(staging))
            {
                TryQuiesceAllDatabases(staging);
                Directory.Delete(staging, recursive: true);
            }
            try
            {
                CopyDirectory(sourceDir, staging);
                if (Directory.Exists(snapshotDir)) Directory.Delete(snapshotDir, recursive: true);
                Directory.Move(staging, snapshotDir);
            }
            catch
            {
                TryDeleteDirectory(staging);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string targetDir)
        {
            var expectedDbPaths = EnumerateDatabaseFiles(snapshotDir)
                .Select(file => Path.Combine(targetDir, Path.GetRelativePath(snapshotDir, file)))
                .ToArray();
            if (Directory.Exists(targetDir))
            {
                EvictAllProjects(targetDir);
                TryQuiesceAllDatabases(targetDir);
                Directory.Delete(targetDir, recursive: true);
            }
            foreach (var dbPath in expectedDbPaths)
            {
                try { StoreFiles.DeleteOrphanSidecars(dbPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            CopyDirectory(snapshotDir, targetDir);
        }

        private static void CopyDirectory(string sourceDir, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, file)), overwrite: true);
            }
        }

        internal static void QuiesceAllDatabases(string dir, bool checkpoint)
        {
            foreach (var dbPath in EnumerateDatabaseFiles(dir))
            {
                StoreFiles.Quiesce(dbPath);
                if (checkpoint && dbPath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase))
                    MotifDatabase.CheckpointHeldExclusively(dbPath);
            }
        }

        internal static void TryQuiesceAllDatabases(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try { QuiesceAllDatabases(dir, checkpoint: false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static IEnumerable<string> EnumerateDatabaseFiles(string dir)
        {
            if (!Directory.Exists(dir)) return [];
            return Directory.EnumerateFiles(dir, "*.motif.db", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(dir, "motif.db", SearchOption.AllDirectories))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static void TryDeleteDirectory(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void EvictAllProjects(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var fwData in Directory.EnumerateFiles(dir, "*.fwdata", SearchOption.AllDirectories))
                SIL.Motif.Commands.Queries.TryWordSessions.Evict(fwData);
        }

        public void Dispose()
        {
            var errors = new List<Exception>();
            void Cleanup(Action action)
            {
                try { action(); }
                catch (Exception exception) { errors.Add(exception); }
            }

            foreach (var server in _sharedServers.Values)
                Cleanup(() => server.DisposeAsync().AsTask().GetAwaiter().GetResult());
            if (_readOnlyBaselineSession is not null)
                Cleanup(() => _readOnlyBaselineSession.DisposeAsync().AsTask().GetAwaiter().GetResult());
            if (_readOnlyNoBaselineSession is not null)
                Cleanup(() => _readOnlyNoBaselineSession.DisposeAsync().AsTask().GetAwaiter().GetResult());
            Cleanup(() => _readOnlyBaselineProject?.Dispose());
            Cleanup(() => _readOnlyNoBaselineProject?.Dispose());
            Cleanup(_sessionGate.Dispose);
            Cleanup(() => _template?.Dispose());
            Cleanup(() => EvictAllProjects(_baselineWorkDir));
            Cleanup(() => EvictAllProjects(_corpusWorkDir));
            Cleanup(() => EvictAllProjects(_root));
            TryQuiesceAllDatabases(_baselineWorkDir);
            TryQuiesceAllDatabases(_corpusWorkDir);
            TryQuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
            if (errors.Count > 0) throw new AggregateException(errors);
        }
    }

    public sealed class CopiedWalkthroughProject(
        string root, string fwDataPath, string managedRoot,
        SeededProject seed, SeededText text, Guid firstMsaId, Guid textId,
        bool ownsRoot = true) : IDisposable
    {
        public string FwDataPath { get; } = fwDataPath;
        public string ManagedRoot { get; } = managedRoot;
        public SeededProject Seed { get; } = seed;
        public SeededText Text { get; } = text;
        public Guid FirstMsaId { get; } = firstMsaId;
        public Guid TextId { get; } = textId;

        public void Dispose()
        {
            SIL.Motif.Commands.Queries.TryWordSessions.Evict(FwDataPath);
            SeededWalkthroughFixture.TryQuiesceAllDatabases(root);
            if (!ownsRoot) return;
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProgressLeavesMissingAndOlderStoresUnchanged(bool older)
    {
        using var project = seeded.CopyProject(pristine);
        var store = Path.ChangeExtension(project.FwDataPath, ".motif.db");
        if (older)
        {
            using var database = ProjectMotifDatabase.Open(project.FwDataPath);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
            command.ExecuteNonQuery();
        }
        string[] StoreFiles() => Directory.GetFiles(Path.GetDirectoryName(store)!, Path.GetFileName(store) + "*")
            .Where(file => !file.EndsWith("-wal", StringComparison.Ordinal) && !file.EndsWith("-shm", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        var files = StoreFiles().ToDictionary(file => file, File.ReadAllBytes);
        var before = File.ReadAllBytes(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full", openStore: false);
        var response = await session.Client.CallToolAsync("motif_progress", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["scope"] = new Dictionary<string, object?> { ["kind"] = "texts" },
        });
        Assert.True(response.IsError, response.StructuredContent?.ToString());
        Assert.Equal(older ? RefusalCodes.StoreOtherVersion : RefusalCodes.ProgressIndexNotReady,
            response.StructuredContent!.Value.GetProperty("code").GetString());
        var sourceResponse = await session.Client.CallToolAsync("motif_progress", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["scope"] = new Dictionary<string, object?> { ["kind"] = "source", ["source"] = "WEB" },
        });
        Assert.True(sourceResponse.IsError, sourceResponse.StructuredContent?.ToString());
        Assert.Equal(older ? RefusalCodes.StoreOtherVersion : RefusalCodes.SourceIndexMissing,
            sourceResponse.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.Equal(files.Keys.Order(StringComparer.Ordinal), StoreFiles());
        foreach (var (file, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
        Assert.Equal(older, File.Exists(store));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "json")]
    [InlineData(false, "fw-md")]
    [InlineData(true, null)]
    [InlineData(true, "json")]
    [InlineData(true, "fw-md")]
    public async Task GdrShowLeavesMissingAndOlderStoresUnchanged(bool older, string? format)
    {
        using var project = seeded.CopyProject(pristine);
        var store = Path.ChangeExtension(project.FwDataPath, ".motif.db");
        if (older)
        {
            using var database = ProjectMotifDatabase.Open(project.FwDataPath);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
            command.ExecuteNonQuery();
        }
        string[] StoreFiles() => Directory.GetFiles(Path.GetDirectoryName(store)!, Path.GetFileName(store) + "*")
            .Where(file => !file.EndsWith("-wal", StringComparison.Ordinal) && !file.EndsWith("-shm", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        var files = StoreFiles().ToDictionary(file => file, File.ReadAllBytes);
        var before = File.ReadAllBytes(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full", openStore: false);
        var arguments = new Dictionary<string, object?> { ["project"] = project.FwDataPath, ["id"] = "GDR-1" };
        if (format is not null) arguments["format"] = format;

        var response = await session.Client.CallToolAsync("motif_guide_show", arguments);

        Assert.Equal(files.Keys.Order(StringComparer.Ordinal).Select(Path.GetFileName), StoreFiles().Select(Path.GetFileName));
        foreach (var (file, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
        Assert.Equal(older, File.Exists(store));
        Assert.True(response.IsError, response.StructuredContent?.ToString());
        Assert.Equal(older ? RefusalCodes.StoreOtherVersion : RefusalCodes.GdrNoBaseline,
            response.StructuredContent!.Value.GetProperty("code").GetString());
    }

    [Fact]
    public async Task GdrShowDoesNotInitializeAnEmptyStoreForTheNotice()
    {
        using var project = seeded.CopyProject(pristine);
        var store = Path.ChangeExtension(project.FwDataPath, ".motif.db");
        File.WriteAllBytes(store, []);
        var files = CaptureStoreFiles(store);
        var before = File.ReadAllBytes(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full", openStore: false);

        var response = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["id"] = "GDR-1",
        });

        AssertStoreFilesUnchanged(store, files);
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
        Assert.DoesNotContain(response.Content.OfType<TextContentBlock>(), block => block.Text.Contains("open Motif Request"));
        Assert.False(response.StructuredContent!.Value.TryGetProperty("openRequestsCount", out _));
    }

    [Fact]
    public async Task GdrShowDoesNotCreateAStoreLeaseForAnOlderStoreNoticeRead()
    {
        using var project = seeded.CopyProject(pristine);
        var store = Path.ChangeExtension(project.FwDataPath, ".motif.db");
        using (var database = ProjectMotifDatabase.Open(project.FwDataPath))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
            command.ExecuteNonQuery();
        }
        File.Delete(store + ".use.lock");
        var files = CaptureStoreFiles(store);
        var before = File.ReadAllBytes(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full", openStore: false);

        var response = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["id"] = "GDR-1",
        });

        AssertStoreFilesUnchanged(store, files);
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
        Assert.DoesNotContain(response.Content.OfType<TextContentBlock>(), block => block.Text.Contains("open Motif Request"));
        Assert.False(response.StructuredContent!.Value.TryGetProperty("openRequestsCount", out _));
        using var check = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        check.Open();
        using var version = check.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal((long)MotifSchema.CurrentSchema - 1, version.ExecuteScalar());
    }

    [Fact]
    public async Task GdrShowCarriesTheOpenRequestNoticeForACurrentStore()
    {
        using var project = seeded.CopyProject(pristine);
        Assert.True(RequestCommands.Create(new CreateRequestRequest(project.FwDataPath,
            MotifProductVersion.CurrentText, "word", "wordform", "wordform", "Check this word.")).Succeeded);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");

        var response = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["id"] = "GDR-1",
        });

        Assert.Equal(1, response.StructuredContent!.Value.GetProperty("openRequestsCount").GetInt32());
        Assert.Contains(response.Content.OfType<TextContentBlock>(), block =>
            block.Text == "You have 1 open Motif Request. Call motif_list_requests to review it.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("json")]
    [InlineData("fw-md")]
    public async Task GdrReadsPreserveJsonAndReturnTheSameMarkdownAsTheCliWithoutWriting(string? format)
    {
        var (project, session) = await seeded.GetReadOnlyBaselineAsync(pristine);
        var before = File.ReadAllBytes(project.FwDataPath);
        var pendingRequest = new PendingChangesRequest(project.FwDataPath, MotifProductVersion.CurrentText);
        var pending = ProjectionJson.Serialize(PendingChanges.Load(pendingRequest).Value);
        var arguments = new List<(string, object?)> { ("id", "GDR-1") };
        if (format is not null) arguments.Add(("format", format));

        var response = await session.CallAsync("motif_guide_show", arguments.ToArray());

        var value = response.GetProperty("result");
        if (format == "fw-md")
        {
            var args = new[] { "guide", "show", "--project", project.FwDataPath, "GDR-1", "--format", "fw-md" };
            var cli = CliInProcess.Run(CliProcess.CreateStartInfo(project.ManagedRoot, null, developerCommands: false, args), args);
            Assert.True(cli.ExitCode == 0, cli.Error);
            Assert.Equal(Encoding.UTF8.GetBytes(cli.Output), Encoding.UTF8.GetBytes(value.GetString()!));
        }
        else
        {
            var shown = SIL.Motif.Commands.Queries.GdrQuery.ShowWhole(new GdrShowRequest(project.FwDataPath, "GDR-1"));
            Assert.Equal(ProjectionJson.Serialize(shown.Value! with { Total = shown.Value.Discussion.Count }),
                ProjectionJson.Serialize(ProjectionJson.Deserialize<GdrShowResponse>(value.GetRawText())));
        }
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
        Assert.Equal(pending, ProjectionJson.Serialize(PendingChanges.Load(pendingRequest).Value));
    }

    [Fact]
    public async Task GuideShowWithNoIdListsTheSectionsAsGuideListDoes()
    {
        var (project, session) = await seeded.GetReadOnlyBaselineAsync(pristine);
        Assert.DoesNotContain(AgentTools.All, tool => tool.Name == "motif_guide_list");

        var response = await session.CallAsync("motif_guide_show");

        var listed = SIL.Motif.Commands.Queries.GdrQuery.ListWhole(new GdrListRequest(project.FwDataPath));
        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        Assert.NotEmpty(listed.Value!.Records);
        Assert.Equal(ProjectionJson.Serialize(listed.Value with { Total = listed.Value.Records.Count }),
            ProjectionJson.Serialize(ProjectionJson.Deserialize<GdrListResponse>(response.GetProperty("result").GetRawText())));
        var withNull = await session.Client.CallToolAsync("motif_guide_show",
            new Dictionary<string, object?> { ["project"] = project.FwDataPath, ["id"] = null });
        Assert.True(withNull.IsError != true, withNull.StructuredContent?.ToString());
    }

    [Fact]
    public async Task GuideShowPagesTheSectionListAndADiscussionWithinTheReadBudget()
    {
        using var project = new WalkthroughProject(pristine, configure: (cache, _, _) =>
        {
            SeededGdrs.Seed(cache);
            SeededGdrs.SeedBulk(cache, sections: 150, paragraphs: 60, paragraphLength: 400);
        });
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath), project.ManagedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");

        var listed = new List<string>();
        string? cursor = null;
        do
        {
            var page = cursor is null ? await session.CallAsync("motif_guide_show") : await session.CallAsync("motif_guide_show", ("cursor", cursor));
            var result = page.GetProperty("result");
            Assert.True(Encoding.UTF8.GetByteCount(result.GetRawText()) <= 8192);
            Assert.Equal(155, result.GetProperty("total").GetInt32());
            listed.AddRange(result.GetProperty("records").EnumerateArray().Select(row => row.GetProperty("id").GetString()!));
            cursor = result.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor is not null);
        Assert.Equal(155, listed.Distinct().Count());

        var paragraphs = 0;
        do
        {
            var page = cursor is null ? await session.CallAsync("motif_guide_show", ("id", "GDR-LONG"))
                : await session.CallAsync("motif_guide_show", ("id", "GDR-LONG"), ("cursor", cursor));
            var result = page.GetProperty("result");
            Assert.True(Encoding.UTF8.GetByteCount(result.GetRawText()) <= 8192);
            paragraphs += result.GetProperty("discussion").GetArrayLength();
            cursor = result.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor is not null);
        Assert.Equal(60, paragraphs);

        var refused = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
            { ["project"] = project.FwDataPath, ["id"] = "GDR-LONG", ["format"] = "fw-md" });
        Assert.True(refused.IsError == true);
        Assert.Contains("guide.show-over-budget", string.Concat(refused.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text)));
        Assert.Contains("out", string.Concat(refused.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text)));
        var outside = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
            { ["project"] = project.FwDataPath, ["id"] = "GDR-LONG", ["format"] = "fw-md", ["out"] = Path.Combine(project.ManagedRoot, "long.md") });
        Assert.True(outside.IsError == true);
        Assert.Contains("read.out-outside-allowed-roots", string.Concat(outside.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text)));
        var markdownFile = MachineScope.Scratch("motif-out", "guide-" + Guid.NewGuid().ToString("N") + ".md");
        var written = await session.CallAsync("motif_guide_show", ("id", "GDR-LONG"), ("format", "fw-md"), ("out", markdownFile));
        Assert.Contains("guide edit GDR-LONG", written.GetProperty("result").GetString());
        Assert.Contains("title-long", File.ReadAllText(markdownFile));
        var limited = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
            { ["project"] = project.FwDataPath, ["id"] = "GDR-LONG", ["format"] = "fw-md", ["limit"] = 3 });
        Assert.True(limited.IsError == true);
    }

    [Theory]
    [InlineData("as_of", "some-draft")]
    [InlineData("format", "fw-md")]
    public async Task GuideShowWithNoIdRefusesAnArgumentThatReadsOneSection(string argument, string value)
    {
        var (project, session) = await seeded.GetReadOnlyNoBaselineAsync(pristine);

        var response = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, [argument] = value,
        });

        Assert.True(response.IsError, response.StructuredContent?.ToString());
        Assert.Equal("tool.invalid-argument", response.StructuredContent!.Value.GetProperty("code").GetString());
    }

    [Fact]
    public async Task GuideCheckReturnsTheCheckTheCliCommandReadsWithoutWriting()
    {
        var (project, session) = await seeded.GetReadOnlyBaselineAsync(pristine);
        var before = File.ReadAllBytes(project.FwDataPath);
        var tool = Assert.Single(AgentTools.All, candidate => candidate.Name == "motif_guide_check");
        Assert.Equal(SIL.Motif.Commands.Catalog.AgentClass.Read, tool.Class);
        Assert.True(tool.ReadOnly);

        var response = await session.CallAsync("motif_guide_check", ("run_blocks", false));

        var direct = SIL.Motif.Commands.Queries.GdrQuery.Check(new GdrCheckRequest(project.FwDataPath, RunBlocks: false), TestActors.Person);
        Assert.True(direct.Succeeded, direct.Refusal?.Message);
        var viaTool = ProjectionJson.Deserialize<GdrCheckResponse>(response.GetProperty("result").GetRawText())!;
        Assert.Equal(ProjectionJson.Serialize(direct.Value! with { Timing = null }),
            ProjectionJson.Serialize(viaTool with { Timing = null }));
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
    }

    [Fact]
    public async Task GuideDecideStagesOneDecisionAsAnAgentAndNeverAnApproval()
    {
        using var project = seeded.RestoreBaselineProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var tool = Assert.Single(AgentTools.All, candidate => candidate.Name == "motif_guide_decide");
        Assert.Equal(SIL.Motif.Commands.Catalog.AgentClass.Draft, tool.Class);
        Assert.False(tool.ReadOnly);
        var before = File.ReadAllBytes(project.FwDataPath);

        var response = await session.CallAsync("motif_guide_decide", ("id", "GDR-1"), ("choosing", "plural -ng"),
            ("over", "plural -ngo"), ("because", "-ngo only appears after vowels"));

        var staged = ProjectionJson.Deserialize<GdrEditResponse>(response.GetProperty("result").GetRawText());
        Assert.Equal("GDR-1", staged!.Abbreviation);
        Assert.True(staged.OperationCount > 0);
        var pending = ProjectionJson.Serialize(PendingChanges.Load(
            new PendingChangesRequest(project.FwDataPath, MotifProductVersion.CurrentText)).Value);
        var shown = await session.CallAsync("motif_guide_show", ("id", "GDR-1"), ("as_of", staged.DraftName), ("format", "fw-md"));
        Assert.Contains("I am choosing plural -ng, because -ngo only appears after vowels.", shown.GetProperty("result").GetString(),
            StringComparison.Ordinal);
        // The agent check on this route is proven in AgentApprovalTests; here the staged text is Guide text only.
        foreach (var approval in new[] { "addRefEvaluations", "removeRefEvaluations", "MotifApprovals" })
            Assert.DoesNotContain(approval, pending, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData(42)]
    [InlineData(null)]
    public async Task GdrReadRejectsAnInvalidFormatWithoutWriting(object? format)
    {
        var (project, session) = await seeded.GetReadOnlyBaselineAsync(pristine);
        var before = File.ReadAllBytes(project.FwDataPath);

        var response = await session.Client.CallToolAsync("motif_guide_show", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, ["id"] = "GDR-1", ["format"] = format,
        });

        Assert.True(response.IsError, response.StructuredContent?.ToString());
        Assert.Equal("tool.invalid-argument", response.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllBytes(project.FwDataPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnderlyingFormToolsStageGuardedWritesWithoutApplying(bool citation)
    {
        using var project = seeded.CopyProject(pristine);
        string alternate;
        string ws;
        string expected;
        if (citation)
        {
            alternate = "";
            ws = seeded.DefaultVernWs;
            expected = seeded.FirstCitationForm;
        }
        else
        {
            (alternate, ws, expected) = AddAlternateFormWithInfo(project, project.Seed);
        }
        var hash = HashProject(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        await session.CallAsync("motif_start_proposal", ("draft", "underlying"),
            ("label", "Restore underlying forms"), ("rationale", "Retain selected source distinctions."));
        var entryId = CanonicalId.FromGuid(project.Seed.FirstEntryId).Value;
        var args = new List<(string, object?)> { ("draft", "underlying"),
            ("target", citation ? entryId : alternate), ("writing_system", ws),
            ("expected_form", "stale"), ("new_form", citation ? "páta" : "pātaʔ") };
        if (!citation) args.Add(("entry", entryId));
        var tool = citation ? "motif_edit_citation_form" : "motif_edit_allomorph_form";
        var staleArgs = args.ToDictionary(pair => pair.Item1, pair => pair.Item2);
        staleArgs["project"] = project.FwDataPath;
        var refused = await session.Client.CallToolAsync(tool, staleArgs);
        Assert.True(refused.IsError);
        args[3] = ("expected_form", expected);
        var result = await session.CallAsync(tool, args.ToArray());
        Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
        var operation = Assert.Single(result.GetProperty("result").GetProperty("operations").EnumerateArray());
        Assert.Equal(citation ? LexEntryCitationFormOperationKinds.SetCitationForm : MoFormFormOperationKinds.SetForm,
            operation.GetProperty("kind").GetString());
        Assert.Equal(hash, HashProject(project.FwDataPath));
    }

    [Fact]
    public async Task LexicalTextToolsStageGuardedEditsAndClearsWithoutChangingSavedBytes()
    {
        using var project = seeded.CopyProject(pristine);
        var bytes = File.ReadAllBytes(project.FwDataPath);
        var sense = CanonicalId.FromGuid(project.Seed.FirstSenseId).Value;
        var entry = CanonicalId.FromGuid(project.Seed.FirstEntryId).Value;
        var gloss = seeded.FirstGloss;
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "lexical-text"),
            ("label", "Lexical text"), ("rationale", "Separate the full meaning from its short gloss and record examples."));
        var proposal = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        object Alternatives(string expected, string text) =>
            new[] { new { writingSystem = "en", expectedText = expected, text } };
        var definition = await session.CallAsync("motif_edit_definition", ("draft", "lexical-text"),
            ("target", sense), ("alternatives", Alternatives("", "full meaning")));
        Assert.True(definition.GetProperty("ok").GetBoolean(), definition.ToString());
        var shortGloss = await session.CallAsync("motif_edit_gloss", ("draft", "lexical-text"),
            ("target", sense), ("alternatives", Alternatives(gloss, "")));
        Assert.True(shortGloss.GetProperty("ok").GetBoolean(), shortGloss.ToString());
        var note = await session.CallAsync("motif_edit_lexical_note", ("draft", "lexical-text"),
            ("target", entry), ("field", "note"), ("alternatives", Alternatives("", "example for this allomorph")));
        Assert.True(note.GetProperty("ok").GetBoolean(), note.ToString());
        var before = ReadDraftState(project.FwDataPath, "lexical-text");
        var stale = await session.Client.CallToolAsync("motif_edit_lexical_note", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, ["draft"] = "lexical-text", ["target"] = sense,
            ["field"] = "grammar-note", ["alternatives"] = Alternatives("stale", "example"),
        });
        Assert.True(stale.IsError);
        Assert.Contains("not the expected 'stale'", ((TextContentBlock)stale.Content[0]).Text, StringComparison.Ordinal);
        AssertDraftStateUnchanged(before, ReadDraftState(project.FwDataPath, "lexical-text"));
        var senseNote = await session.CallAsync("motif_edit_lexical_note", ("draft", "lexical-text"),
            ("target", sense), ("field", "grammar-note"), ("alternatives", Alternatives("", "example")));
        Assert.True(senseNote.GetProperty("ok").GetBoolean(), senseNote.ToString());
        AssertDraftComposers(project.FwDataPath, "lexical-text", proposal,
            ["EditDefinition", "EditGloss", "EditLexicalNote", "EditLexicalNote"]);
        Assert.Equal(bytes, File.ReadAllBytes(project.FwDataPath));
    }

    [Fact]
    public async Task DefinitionGuardsKeepLookupTextLiteralThroughMcp()
    {
        using var project = seeded.CopyProject(pristine);
        var loader = new FwDataProjectLoader();
        void SaveDefinition(string text)
        {
            using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
            using var cache = loader.LoadCacheForWrite(project.FwDataPath, cacheLease);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(project.Seed.FirstSenseId)
                    .Definition.set_String(cache.DefaultAnalWs, text));
            loader.Save(cache);
        }
        SaveDefinition("lookup:not-a-reference");
        var sense = CanonicalId.FromGuid(project.Seed.FirstSenseId).Value;
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        foreach (var (draft, text) in new[] { ("literal-edit", "changed"), ("literal-clear", "") })
        {
            await session.CallAsync("motif_start_proposal", ("draft", draft),
                ("label", "Edit definition"), ("rationale", "Check the literal guard."));
            var result = await session.CallAsync("motif_edit_definition", ("draft", draft), ("target", sense),
                ("alternatives", new[] { new { writingSystem = "en", expectedText = "lookup:not-a-reference", text } }));
            Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
            var operation = Assert.Single(result.GetProperty("result").GetProperty("operations").EnumerateArray());
            Assert.Contains(text == "" ? "clearDefinition" : "setDefinition", operation.GetProperty("kind").GetString());
        }
        SaveDefinition(CanonicalId.FromGuid(project.Seed.SecondSenseId).Value);
        await session.CallAsync("motif_start_proposal", ("draft", "literal-stale"),
            ("label", "Edit definition"), ("rationale", "Check the literal guard."));
        var refused = await session.Client.CallToolAsync("motif_edit_definition", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, ["draft"] = "literal-stale", ["target"] = sense,
            ["alternatives"] = new[] { new { writingSystem = "en", expectedText = "lookup:sense:motifb|second seeded gloss", text = "changed" } },
        });
        Assert.True(refused.IsError);
        Assert.Contains("not the expected", ((TextContentBlock)refused.Content[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryDoNotParseToolStagesWithoutApplying()
    {
        using var project = seeded.CopyProject(pristine);
        var projectHash = HashProject(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        await session.CallAsync("motif_start_proposal", ("draft", "entry-flag"),
            ("label", "Flag entry"), ("rationale", "Review the entry flag."));

        var result = await session.CallAsync("motif_set_entry_do_not_parse", ("draft", "entry-flag"),
            ("target", CanonicalId.FromGuid(project.Seed.FirstEntryId).Value),
            ("expected_do_not_parse", false), ("do_not_parse", true));

        Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
        var operation = Assert.Single(result.GetProperty("result").GetProperty("operations").EnumerateArray());
        Assert.Equal(LexEntryDoNotUseForParsingOperationKinds.SetDoNotUseForParsing,
            operation.GetProperty("kind").GetString());
        Assert.Equal(projectHash, HashProject(project.FwDataPath));
    }

    [Fact]
    public async Task GrammarCheckAndWarningsReturnMcpErrorsWithoutABaseline()
    {
        using var project = seeded.CopyProject(pristine);
        var profile = Path.Combine(project.ManagedRoot, "grammar-tools.json");
        File.WriteAllText(profile, """
            {"name":"grammar-tools","tools":[{"tool":"motif_check_grammar"},{"tool":"motif_findings"}]}
            """);
        await using var session = await Session.StartAsync(project.FwDataPath,
            new McpLaunchOptions(Profile: profile));
        var arguments = new Dictionary<string, object?> { ["project"] = project.FwDataPath };

        foreach (var tool in new[] { "motif_check_grammar", "motif_findings" })
        {
            var result = await session.Client.CallToolAsync(tool, arguments);

            Assert.True(result.IsError);
            Assert.Equal("baseline.missing", result.StructuredContent!.Value.GetProperty("code").GetString());
            // This profile hides the capture tool, so the step names the CLI verb and the full profile.
            Assert.Contains("Run `motif baseline capture",
                ((TextContentBlock)Assert.Single(result.Content)).Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AffixAuthoringToolsRouteEntryConditionsAndAnAlternateForm()
    {
        using var project = seeded.CopyProject(pristine);
        var projectHash = HashProject(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        await session.CallAsync("motif_start_proposal", ("draft", "affix-authoring"),
            ("label", "Author a conditioned prefix"), ("rationale", "Each form names its conditions."));

        var category = CanonicalId.FromGuid(project.Seed.PartOfSpeechId).Value;
        var inflectionClass = await session.CallAsync("motif_add_inflection_class", ("draft", "affix-authoring"),
            ("category", category), ("name", "1/2"), ("ws", "en"));
        Assert.True(inflectionClass.GetProperty("ok").GetBoolean(), inflectionClass.ToString());
        var classCreate = Assert.Single(inflectionClass.GetProperty("result").GetProperty("operations").EnumerateArray(),
            operation => operation.GetProperty("kind").GetString() == "grammar/partOfSpeech/createInflectionClasses");
        var classId = classCreate.GetProperty("entityId").GetString()!;

        var phoneme = await session.CallAsync("motif_add_phoneme", ("draft", "affix-authoring"),
            ("name", "z"), ("representations", new[] { "z" }));
        Assert.True(phoneme.GetProperty("ok").GetBoolean(), phoneme.ToString());
        Assert.StartsWith($"Draft now has {phoneme.GetProperty("result").GetProperty("operationCount").GetInt32()} operations.",
            phoneme.GetProperty("next").GetString(), StringComparison.Ordinal);
        var phonemeCreate = Assert.Single(phoneme.GetProperty("result").GetProperty("operations").EnumerateArray(),
            operation => operation.GetProperty("kind").GetString()!.EndsWith("/createPhonemes", StringComparison.Ordinal));
        var phonemeId = phonemeCreate.GetProperty("entityId").GetString()!;

        var environment = await session.CallAsync("motif_add_environment", ("draft", "affix-authoring"),
            ("name", "after a"), ("left", new[] { new { phoneme = phonemeId } }),
            ("right", Array.Empty<object>()));
        Assert.True(environment.GetProperty("ok").GetBoolean(), environment.ToString());
        Assert.StartsWith($"Draft now has {environment.GetProperty("result").GetProperty("operationCount").GetInt32()} operations.",
            environment.GetProperty("next").GetString(), StringComparison.Ordinal);
        var environmentCreate = Assert.Single(environment.GetProperty("result").GetProperty("operations").EnumerateArray(),
            operation => operation.GetProperty("kind").GetString()!.EndsWith("/createEnvironments", StringComparison.Ordinal));
        var environmentId = environmentCreate.GetProperty("entityId").GetString()!;
        var prefix = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value;

        var entry = await session.CallAsync("motif_add_lexical_entry", ("draft", "affix-authoring"),
            ("form", "m"), ("form_ws", "fr"), ("morph_type", prefix), ("gloss", "class 1/2"),
            ("analysis_ws", "en"), ("msa", new { kind = "inflectional", category }),
            ("inflection_classes", new[] { classId }), ("environments", new[] { environmentId }));
        Assert.True(entry.GetProperty("ok").GetBoolean(), entry.ToString());
        var entryOperations = entry.GetProperty("result").GetProperty("operations").EnumerateArray().ToArray();
        Assert.Contains(entryOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moAffixForm/addRefInflectionClasses");
        Assert.Contains(entryOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moAffixAllomorph/addRefPhoneEnv");
        var entryCreate = Assert.Single(entryOperations, operation =>
            operation.GetProperty("kind").GetString() == "lexical/lexDb/createEntries");
        var entryId = entryCreate.GetProperty("entityId").GetString()!;

        var alternate = await session.CallAsync("motif_add_alternate_form", ("draft", "affix-authoring"),
            ("entry", "entry:" + entryId), ("form", "mw"), ("form_ws", "fr"), ("morph_type", prefix),
            ("inflection_classes", new[] { classId }), ("environments", new[] { environmentId }));
        Assert.True(alternate.GetProperty("ok").GetBoolean(), alternate.ToString());
        var alternateOperations = alternate.GetProperty("result").GetProperty("operations").EnumerateArray().ToArray();
        Assert.Contains(alternateOperations, operation =>
            operation.GetProperty("kind").GetString() == "lexical/lexEntry/createAlternateForms");
        Assert.Contains(alternateOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moAffixForm/addRefInflectionClasses");
        Assert.Contains(alternateOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moAffixAllomorph/addRefPhoneEnv");
        Assert.Equal(projectHash, HashProject(project.FwDataPath));
    }

    [Fact]
    public async Task OneBatchCreatesAnEnvironmentAndPointsAnAlternateFormAtItByLabelAndProposalsListsTheDraftLabel()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        await session.CallAsync("motif_start_proposal", ("draft", "batch-labels"),
            ("label", "Environment then allomorph"), ("rationale", "One batch names what it creates."));

        var batch = AgentTools.All.Single(tool => tool.Name == "motif_compose_batch");
        var item = batch.InputSchema["properties"]!["intents"]!["items"]!["oneOf"]![0]!["properties"]!.AsObject();
        Assert.True(item.ContainsKey("as"));

        var phoneme = await session.CallAsync("motif_add_phoneme", ("draft", "batch-labels"),
            ("name", "q"), ("representations", new[] { "q" }));
        var phonemeId = Assert.Single(phoneme.GetProperty("result").GetProperty("operations").EnumerateArray(),
            operation => operation.GetProperty("kind").GetString()!.EndsWith("/createPhonemes", StringComparison.Ordinal))
            .GetProperty("entityId").GetString()!;
        var prefix = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
        var composed = await session.CallAsync("motif_compose_batch", ("draft", "batch-labels"), ("intents", new object[]
        {
            new { verb = "compose-author-environment", @as = "env",
                intent = new { name = "after q", left = new[] { new { phoneme = phonemeId } }, right = Array.Empty<object>() } },
            new { verb = "compose-author-alternate-form",
                intent = new { entry = "entry:" + CanonicalId.FromGuid(project.Seed.FirstEntryId).Value, form = "mw", formWs = "fr",
                    morphType = prefix, environments = new[] { "@env" } } },
        }));
        Assert.True(composed.GetProperty("ok").GetBoolean(), composed.ToString());
        var operations = composed.GetProperty("result").GetProperty("intents").EnumerateArray()
            .SelectMany(intent => intent.GetProperty("operations").EnumerateArray()).ToArray();
        var environmentId = Assert.Single(operations, operation =>
            operation.GetProperty("kind").GetString()!.EndsWith("/createEnvironments", StringComparison.Ordinal))
            .GetProperty("entityId").GetString()!;
        Assert.Contains(operations, operation =>
            operation.GetProperty("kind").GetString()!.EndsWith("/addRefPhoneEnv", StringComparison.Ordinal));
        Assert.False(string.IsNullOrEmpty(environmentId));

        var listed = await session.CallAsync("motif_proposals");
        Assert.Equal("Environment then allomorph", Assert.Single(listed.GetProperty("result").GetProperty("proposals")
            .EnumerateArray()).GetProperty("label").GetString());
    }

    [Fact]
    public async Task DerivationalRestrictionToolSetsTheClassOnAStagedDerivationalEntryAndAlternateFormClassesAreRefused()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        await session.CallAsync("motif_start_proposal", ("draft", "derivational"),
            ("label", "Restrict a derivational prefix"), ("rationale", "Only marked stems take it."));
        var category = CanonicalId.FromGuid(project.Seed.PartOfSpeechId).Value;
        var inflectionClass = await session.CallAsync("motif_add_inflection_class", ("draft", "derivational"),
            ("category", category), ("name", "1/2"), ("ws", "en"));
        var classId = Assert.Single(inflectionClass.GetProperty("result").GetProperty("operations").EnumerateArray(),
            operation => operation.GetProperty("kind").GetString() == "grammar/partOfSpeech/createInflectionClasses")
            .GetProperty("entityId").GetString()!;
        var derived = await session.CallAsync("motif_add_part_of_speech", ("draft", "derivational"),
            ("name", "Derived"), ("ws", "en"));
        var derivedId = derived.GetProperty("result").GetProperty("operations").EnumerateArray()
            .First(operation => operation.TryGetProperty("entityId", out _)).GetProperty("entityId").GetString()!;
        var prefix = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value;
        var entry = await session.CallAsync("motif_add_lexical_entry", ("draft", "derivational"),
            ("form", "pag"), ("form_ws", "fr"), ("morph_type", prefix), ("gloss", "agentive"), ("analysis_ws", "en"),
            ("msa", new { kind = "derivational", category, toCategory = derivedId }));
        Assert.True(entry.GetProperty("ok").GetBoolean(), entry.ToString());
        var entryOperations = entry.GetProperty("result").GetProperty("operations").EnumerateArray().ToArray();
        var msaId = Assert.Single(entryOperations, operation =>
            operation.GetProperty("kind").GetString() == "lexical/lexEntry/createMorphoSyntaxAnalyses")
            .GetProperty("entityId").GetString()!;
        var entryId = Assert.Single(entryOperations, operation =>
            operation.GetProperty("kind").GetString() == "lexical/lexDb/createEntries").GetProperty("entityId").GetString()!;

        var restricted = await session.CallAsync("motif_edit_derivational_affix_restriction", ("draft", "derivational"),
            ("msa", msaId), ("from_inflection_class", classId));

        Assert.True(restricted.GetProperty("ok").GetBoolean(), restricted.ToString());
        Assert.Contains(restricted.GetProperty("result").GetProperty("operations").EnumerateArray(), operation =>
            operation.GetProperty("kind").GetString() == "grammar/moDerivAffMsa/setFromInflectionClass");
        var refused = await session.Client.CallToolAsync("motif_add_alternate_form", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, ["draft"] = "derivational", ["entry"] = "entry:" + entryId,
            ["form"] = "mag", ["form_ws"] = "fr", ["morph_type"] = prefix, ["inflection_classes"] = new[] { classId },
        });
        Assert.True(refused.IsError);
        Assert.Contains("compose-edit-derivational-affix-restriction", ((TextContentBlock)refused.Content[0]).Text);
    }

    [Fact]
    public async Task MotifQueryNamesTheCursorOfTheRowsAPageLeftOut()
    {
        using var project = seeded.RestoreBaselineProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");

        var first = await session.CallAsync("motif_query", ("from", "objects"), ("where", "class is morph_type"), ("limit", 1));
        var result = first.GetProperty("result");
        Assert.True(result.GetProperty("total").GetInt32() > 1);
        var cursor = result.GetProperty("nextCursor").GetString()!;
        Assert.Contains("cursor=" + cursor, first.GetProperty("next").GetString(), StringComparison.Ordinal);

        var second = await session.CallAsync("motif_query", ("from", "objects"), ("where", "class is morph_type"), ("limit", 200), ("cursor", cursor));
        var rest = second.GetProperty("result");
        Assert.Equal(result.GetProperty("total").GetInt32() - 1, rest.GetProperty("rows").GetArrayLength());
        Assert.False(rest.TryGetProperty("nextCursor", out _));
    }

    [Fact]
    public async Task KnownProjectSelectorsKeepDraftsInTheirOwnProjectsInOneSession()
    {
        using var first = seeded.CopyProject(pristine);
        using var second = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(first.FwDataPath, "full");
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), second.FwDataPath, "second");

        var firstDraft = await session.CallAsync("motif_start_proposal", ("draft", "shared-name"),
            ("label", "First project"), ("rationale", "One linguistic claim."));
        var secondDraft = await session.CallAsync("motif_start_proposal", ("project", second.FwDataPath),
            ("draft", "shared-name"), ("label", "Second project"), ("rationale", "The related claim in the first project."));
        var firstId = firstDraft.GetProperty("result").GetProperty("proposalId").GetString();
        var secondId = secondDraft.GetProperty("result").GetProperty("proposalId").GetString();
        Assert.NotEqual(firstId, secondId);
        var firstProposals = await session.CallAsync("motif_proposals");
        var secondProposals = await session.CallAsync("motif_proposals", ("project", second.FwDataPath));
        Assert.Equal(firstId, Assert.Single(firstProposals.GetProperty("result").GetProperty("proposals")
            .EnumerateArray()).GetProperty("proposalId").GetString());
        Assert.Equal(secondId, Assert.Single(secondProposals.GetProperty("result").GetProperty("proposals")
            .EnumerateArray()).GetProperty("proposalId").GetString());
    }

    [Fact]
    public async Task DefaultMcpToolsAuthorStructuredLexicalAndGrammarIntentsThroughFinalizeAndDryRun()
    {
        using var project = seeded.RestoreBaselineProject(pristine);
        await using var runner = new InProcessRunnerLauncher(
            new JobRunnerLaunchOptions(project.ManagedRoot, FakeParser.ExecutablePath));
        await using var session = await Session.StartAsync(project.FwDataPath, new McpLaunchOptions(Profile: "full", Runner: runner));

        var listed = await session.Client.ListToolsAsync();
        Assert.All(new[]
        {
            "motif_add_part_of_speech",
            "motif_add_lexical_entry",
            "motif_compose_batch",
        }, name => Assert.Contains(listed, tool => tool.Name == name));

        var started = await session.CallAsync("motif_start_proposal", ("draft", "author-grammar"),
            ("label", "Add a noun and a short sound inventory"),
            ("rationale", "The synthetic grammar needs one new noun entry."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;

        var morphTypes = await session.CallAsync("motif_query", ("from", "objects"), ("where", "class is morph_type"), ("limit", 200));
        var stemTypeId = morphTypes.GetProperty("result").GetProperty("rows").EnumerateArray()
            .Single(item => string.Equals(item.GetProperty("label").GetString(), "stem", StringComparison.OrdinalIgnoreCase))
            .GetProperty("id").GetString()!;

        var partOfSpeech = await session.CallAsync("motif_add_part_of_speech", ("draft", "author-grammar"),
            ("name", "McpNoun"), ("ws", "en"), ("abbreviation", "mcpn"));
        var categoryId = partOfSpeech.GetProperty("result").GetProperty("operations").EnumerateArray()
            .First(operation => operation.TryGetProperty("entityId", out _))
            .GetProperty("entityId").GetString()!;

        var affixSlot = await session.CallAsync("motif_add_affix_slot", ("draft", "author-grammar"),
            ("category", categoryId), ("name", "McpSuffixSlot"), ("ws", "en"), ("optional", false));
        var slotId = affixSlot.GetProperty("result").GetProperty("operations").EnumerateArray()
            .First(operation => operation.TryGetProperty("entityId", out _))
            .GetProperty("entityId").GetString()!;

        var entry = await session.CallAsync("motif_add_lexical_entry", ("draft", "author-grammar"),
            ("form", "mcpnoun"), ("form_ws", "fr"), ("morph_type", stemTypeId),
            ("gloss", "MCP noun"), ("analysis_ws", "en"),
            ("msa", new { kind = "stem", category = categoryId }));
        Assert.True(entry.GetProperty("result").GetProperty("operationCount").GetInt32() > 0);
        var entryId = Assert.Single(entry.GetProperty("result").GetProperty("operations").EnumerateArray(),
            operation => operation.GetProperty("kind").GetString() == "lexical/lexDb/createEntries")
            .GetProperty("entityId").GetString()!;

        var batch = await session.CallAsync("motif_compose_batch", ("draft", "author-grammar"), ("intents", new object[]
        {
            new { verb = "compose-author-affix-template", intent = new
            {
                category = categoryId,
                name = "McpTemplate",
                ws = "en",
                prefixSlots = Array.Empty<string>(),
                suffixSlots = new[] { slotId },
                final = true,
            } },
            new { verb = "compose-author-phoneme", intent = new { name = "McpZ", representations = new[] { "z" } } },
            new { verb = "compose-author-phoneme", intent = new { name = "McpQ", representations = new[] { "q" } } },
            new { verb = "compose-author-alternate-form", intent = new
            {
                entry = "entry:" + entryId,
                form = "mcpnoun-alt",
                formWs = "fr",
                morphType = stemTypeId,
            } },
        }));
        var batchIntents = batch.GetProperty("result").GetProperty("intents");
        Assert.Equal(4, batchIntents.GetArrayLength());
        var alternateIntent = batchIntents.EnumerateArray()
            .Single(intent => intent.GetProperty("verb").GetString() == "compose-author-alternate-form");
        Assert.Contains(alternateIntent.GetProperty("operations").EnumerateArray(), operation =>
            operation.GetProperty("kind").GetString() == "lexical/lexEntry/createAlternateForms");
        Assert.True(batch.GetProperty("result").GetProperty("operationCount").GetInt32() > 0);

        var suffixTypeId = morphTypes.GetProperty("result").GetProperty("rows").EnumerateArray()
            .Single(item => string.Equals(item.GetProperty("label").GetString(), "suffix", StringComparison.OrdinalIgnoreCase))
            .GetProperty("id").GetString()!;
        var affix = await session.CallAsync("motif_add_lexical_entry", ("draft", "author-grammar"),
            ("form", "mcp-sfx"), ("form_ws", "fr"), ("morph_type", suffixTypeId),
            ("gloss", "MCP suffix"), ("analysis_ws", "en"),
            ("msa", new { kind = "inflectional", category = categoryId, slots = new[] { slotId } }));
        Assert.True(affix.GetProperty("result").GetProperty("operationCount").GetInt32() > 0);

        var dryRun = await session.CallAsync("motif_dry_run", ("proposal", proposalId));
        Assert.True(dryRun.GetProperty("ok").GetBoolean(), dryRun.ToString());
        Assert.True(dryRun.GetProperty("result").GetProperty("evidenceCurrent").GetBoolean());

        await session.CallAsync("motif_proposal_black", ("proposal_id", proposalId), ("rung", 1), ("section", "test fixture"));
        var finalized = await session.CallAsync("motif_finalize_proposal", ("draft", "author-grammar"));
        Assert.Equal(proposalId, finalized.GetProperty("result").GetProperty("proposalId").GetString());
    }

    [Fact]
    public async Task TheBatchStagesARetirementIntentWithTheOrdinaryIntentBeforeIt()
    {
        using var project = seeded.CopyProject(pristine);
        var retirementIntent = AddDuplicateAffixRetirementIntent(project, project.Seed);
        await using var experimental = await seeded.BindSharedAsync(project.FwDataPath, "parsimony-experimental");

        const string controlDraft = "batch-retirement-control";
        await experimental.CallAsync("motif_start_proposal", ("draft", controlDraft),
            ("label", "Retire one duplicate alternate"), ("rationale", "Use the specialized retirement path."));
        var retired = await experimental.CallAsync("motif_retire_allomorph", ("draft", controlDraft),
            ("intent_json", retirementIntent));
        Assert.True(retired.GetProperty("ok").GetBoolean(), retired.ToString());
        Assert.True(retired.GetProperty("result").GetProperty("operationCount").GetInt32() > 0);

        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        const string safeDraft = "batch-retirement-safe-control";
        await session.CallAsync("motif_start_proposal", ("draft", safeDraft),
            ("label", "Stage an ordinary phoneme"), ("rationale", "Confirm the safe composer accepts this intent."));
        var safe = await session.CallAsync("motif_add_phoneme", ("draft", safeDraft),
            ("name", "T1SafeRetirement"), ("representations", new[] { "t1r" }));
        Assert.True(safe.GetProperty("result").GetProperty("operationCount").GetInt32() > 0);

        const string batchDraft = "batch-retirement-staged";
        await session.CallAsync("motif_start_proposal", ("draft", batchDraft),
            ("label", "Stage both"), ("rationale", "The batch takes every composer verb the CLI file does."));
        using var parsedRetirement = JsonDocument.Parse(retirementIntent);
        var result = await session.Client.CallToolAsync("motif_compose_batch", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["draft"] = batchDraft,
            ["guide"] = "GDR-1",
            ["intents"] = new object[]
            {
                new { verb = "compose-author-phoneme", intent = new { name = "T1BatchSafeRetirement", representations = new[] { "t1q" } } },
                new { verb = "retire-allomorph", intent = parsedRetirement.RootElement.Clone() },
            },
        });

        Assert.True(result.IsError != true, ((TextContentBlock)result.Content[0]).Text);
        var batched = result.StructuredContent!.Value.GetProperty("result");
        Assert.Equal(new[] { "AuthorPhoneme", "RetireAllomorph" }, batched.GetProperty("intents").EnumerateArray()
            .Select(intent => intent.GetProperty("composerName").GetString()!).ToArray());
        Assert.True(batched.GetProperty("operationCount").GetInt32() > 0);
    }

    private static string ComposeProfile(string folder)
    {
        var path = Path.Combine(folder, "compose-profile.json");
        File.WriteAllText(path, """
            {"name":"compose-only","noInstructions":true,
             "tools":[{"tool":"motif_start_proposal"},{"tool":"motif_compose"}]}
            """);
        return path;
    }

    private static async Task<CallToolResult> ComposeSteps(Session session, string draft, params object[] steps) =>
        await session.Client.CallToolAsync("motif_compose", new Dictionary<string, object?>
        {
            ["project"] = session.ProjectPath,
            ["guide"] = "GDR-1",
            ["draft"] = draft,
            ["steps"] = steps,
        });

    [Fact]
    public async Task ACompositionStepRunsARetirement()
    {
        using var project = seeded.CopyProject(pristine);
        var retirementIntent = AddDuplicateAffixRetirementIntent(project, project.Seed);
        using var parsed = JsonDocument.Parse(retirementIntent);
        await using var session = await Session.StartAsync(project.FwDataPath,
            new McpLaunchOptions(Profile: ComposeProfile(project.ManagedRoot)));
        await session.CallAsync("motif_start_proposal", ("draft", "step-retirement"),
            ("label", "Retire one duplicate alternate"), ("rationale", "Compose it as a step."));

        var composed = await ComposeSteps(session, "step-retirement",
            new { verb = "retire-allomorph", intent = parsed.RootElement.Clone() });

        Assert.True(composed.IsError != true, ((TextContentBlock)composed.Content[0]).Text);
        var result = composed.StructuredContent!.Value.GetProperty("result");
        Assert.Equal("RetireAllomorph", result.GetProperty("intents")[0].GetProperty("composerName").GetString());
        Assert.True(result.GetProperty("operationCount").GetInt32() > 0);
    }

    [Theory]
    [InlineData("motif_trial", "wait_seconds")]
    [InlineData("motif_trial", "no_background")]
    [InlineData("motif_dry_run", "wait_terminal")]
    public async Task ARemovedWaitArgumentIsRefusedWithWhatToDo(string tool, string argument)
    {
        var (project, session) = await seeded.GetReadOnlyNoBaselineAsync(pristine);
        var refused = await session.Client.CallToolAsync(tool, new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            [argument] = 1,
        });
        Assert.True(refused.IsError);
        Assert.Contains($"Leave out {argument}: {tool} always waits",
            ((TextContentBlock)refused.Content[0]).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("motif_disposition_list", "offset", 0)]
    [InlineData("motif_import_record", "page", 1)]
    public async Task TheOldPagingArgumentsAreRefusedAsUnknown(string tool, string argument, int value)
    {
        var (project, session) = await seeded.GetReadOnlyNoBaselineAsync(pristine);
        var refused = await session.Client.CallToolAsync(tool, new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            [argument] = value,
        });
        Assert.True(refused.IsError);
        Assert.Equal("tool.unknown-argument", refused.StructuredContent!.Value.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AddFeatureValueToolComposesItsOperationsIntoTheDraftAndRefusesUnknownArguments()
    {
        using var project = seeded.CopyProject(pristine);
        var (featStruc, feature, value) = SeedFeatureStructureWithClosedFeature(project);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "feature-value"),
            ("label", "Add a feature value"), ("rationale", "The structure needs one specification."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;

        var added = await session.CallAsync("motif_add_feature_value", ("draft", "feature-value"),
            ("feat_struc", featStruc), ("feature", feature), ("value", value));

        Assert.True(added.GetProperty("ok").GetBoolean(), added.ToString());
        Assert.Equal(3, added.GetProperty("result").GetProperty("operationCount").GetInt32());
        AssertDraftComposers(project.FwDataPath, "feature-value", proposalId, ["AuthorFeatureValue"]);
        var staged = JsonDocument.Parse(ReadDraftState(project.FwDataPath, "feature-value").ProposalJson).RootElement
            .GetProperty("operations").EnumerateArray().Select(operation => operation.GetProperty("kind").GetString());
        Assert.Equal(["grammar/fsFeatStruc/createFeatureSpecs", "grammar/fsFeatureSpecification/setFeature",
            "grammar/fsClosedValue/setValue"], staged);

        var before = ReadDraftState(project.FwDataPath, "feature-value");
        var refused = await session.Client.CallToolAsync("motif_add_feature_value", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["draft"] = "feature-value",
            ["feat_struc"] = featStruc,
            ["feature"] = feature,
            ["notAField"] = "x",
        });
        Assert.True(refused.IsError);
        Assert.Equal("tool.unknown-argument", refused.StructuredContent!.Value.GetProperty("code").GetString());
        AssertDraftStateUnchanged(before, ReadDraftState(project.FwDataPath, "feature-value"));
    }

    [Fact]
    public async Task AddAllomorphRequiredFeaturesToolStagesItsOwningCreateAndValuesWithoutApplying()
    {
        using var project = seeded.CopyProject(pristine);
        var (_, feature, value) = SeedFeatureStructureWithClosedFeature(project);
        string form;
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(project.FwDataPath, cacheLease))
        {
            var category = CanonicalId.FromGuid(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.First().Guid);
            var operations = SIL.Motif.Runner.Composers.AuthorLexicalEntryComposer.Build(cache, new("pa",
                cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs),
                CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix), "synthetic",
                cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs),
                new(SIL.Motif.Runner.Composers.LexicalEntryMsaKind.Derivational, category, category)));
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var operation in operations)
                    SIL.Motif.Runner.Operations.OperationHandlerRegistry.Resolve(operation.Kind, "allomorph tool fixture")
                        .ApplyAndCaptureEffect(cache, operation, []);
            });
            form = operations.Single(operation => operation.Kind == SIL.Motif.Runner.Operations.LexEntryLexemeFormOperationKinds.CreateLexemeForm)
                .EntityId!.Value.Value;
            loader.Save(cache);
        }
        var bytes = File.ReadAllBytes(project.FwDataPath);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "required-features"),
            ("label", "Select prefix forms"), ("rationale", "Select by the stem's features."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var added = await session.CallAsync("motif_add_allomorph_required_features", ("draft", "required-features"),
            ("allomorph", form));
        Assert.True(added.GetProperty("ok").GetBoolean(), added.ToString());
        var structure = Assert.Single(added.GetProperty("result").GetProperty("createdObjects").EnumerateArray())
            .GetProperty("id").GetString();
        var selected = await session.CallAsync("motif_add_feature_value", ("draft", "required-features"),
            ("feat_struc", structure), ("feature", feature), ("value", value));
        Assert.True(selected.GetProperty("ok").GetBoolean(), selected.ToString());
        AssertDraftComposers(project.FwDataPath, "required-features", proposalId,
            ["AuthorAllomorphRequiredFeatures", "AuthorFeatureValue"]);
        Assert.Equal(bytes, File.ReadAllBytes(project.FwDataPath));
    }

    private (string FeatStruc, string Feature, string Value) SeedFeatureStructureWithClosedFeature(
        CopiedWalkthroughProject project)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = loader.LoadCacheForWrite(project.FwDataPath, cacheLease);
        var msa = (IMoStemMsa)cache.ServiceLocator.GetInstance<ILexSenseRepository>()
            .GetObject(project.Seed.FirstSenseId).MorphoSyntaxAnalysisRA;
        var featStrucGuid = Guid.NewGuid();
        Guid featureGuid = default, valueGuid = default;
        UndoableUnitOfWorkHelper.Do("test setup", "test setup", cache.ServiceLocator.GetInstance<IActionHandler>(), () =>
        {
            MoStemMsaMsFeaturesCreateLowering.Apply(cache, msa, featStrucGuid);
            var closed = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(closed);
            var symbolic = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            closed.ValuesOC.Add(symbolic);
            featureGuid = closed.Guid;
            valueGuid = symbolic.Guid;
        });
        loader.Save(cache);
        return (CanonicalId.FromGuid(featStrucGuid).Value, CanonicalId.FromGuid(featureGuid).Value,
            CanonicalId.FromGuid(valueGuid).Value);
    }

    [Fact]
    public async Task AnEmptyDraftCanBeWithdrawnThroughMcp()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");

        var started = await session.CallAsync("motif_start_proposal", ("draft", "empty-draft"),
            ("label", "An empty draft"), ("rationale", "No change was needed."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;

        var withdrawn = await session.CallAsync("motif_withdraw_proposal", ("proposal", proposalId));

        Assert.Equal("withdrawn", withdrawn.GetProperty("result").GetProperty("status").GetString());

        var reused = await session.CallAsync("motif_start_proposal", ("draft", "empty-draft"),
            ("label", "A replacement draft"), ("rationale", "The same short name is available again."));
        Assert.NotEqual(proposalId, reused.GetProperty("result").GetProperty("proposalId").GetString());
    }

    [Fact]
    public async Task AMotifWrittenHistoryNoteIsShownInTheProposalRead()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "history-draft"),
            ("label", "A history draft"), ("rationale", "Why this draft exists."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        using (var database = ProjectMotifDatabase.Open(project.FwDataPath))
            Assert.Equal(SIL.Motif.Worker.Store.CommentWriteOutcome.Written, new SIL.Motif.Worker.Store.ProposalDiscussionRepository(database)
                .AddSystemNote(CanonicalId.Parse(proposalId), "An agent used [agents] may-remove-unknown-author = true removing 1 unknown-author change(s): C1.").Outcome);

        var shown = await session.CallAsync("motif_proposals", ("proposal", proposalId));
        var note = shown.GetProperty("result").GetProperty("comments")[0];
        Assert.Equal("system", note.GetProperty("kind").GetString());
        Assert.Equal("Motif", note.GetProperty("authorLabel").GetString());
        Assert.Contains("may-remove-unknown-author = true", note.GetProperty("markdown").GetString(), StringComparison.Ordinal);
        Assert.Contains("C1", note.GetProperty("markdown").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommentTheLinguistLeftIsReportedOnEveryResultAboutTheProposalUntilTheNextRationale()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "noted-draft"),
            ("label", "A noted draft"), ("rationale", "Why this draft exists."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        Assert.False(started.GetProperty("result").GetProperty("commentsChanged").GetBoolean());

        var noted = SIL.Motif.Commands.ProposalComments.Add(new SIL.Motif.Commands.Requests.AddCommentRequest(
            project.FwDataPath, SIL.Motif.Host.MotifProductVersion.CurrentText, proposalId, "Please explain the gloss.", "John"));
        Assert.True(noted.Succeeded, noted.Refusal?.Message);

        var shown = await session.CallAsync("motif_proposals", ("proposal", proposalId));
        var result = shown.GetProperty("result");
        Assert.True(result.GetProperty("commentsChanged").GetBoolean());
        Assert.Equal("Please explain the gloss.", result.GetProperty("comments")[0].GetProperty("markdown").GetString());
        Assert.Contains("left a Comment", shown.GetProperty("next").GetString(), StringComparison.Ordinal);

        var batched = await session.CallAsync("motif_compose_batch", ("draft", "noted-draft"), ("intents", new object[]
        {
            new { verb = "compose-author-phoneme", intent = new { name = "NoteBatchPhoneme", representations = new[] { "nb" } } },
        }));
        Assert.True(batched.GetProperty("result").GetProperty("commentsChanged").GetBoolean(), batched.ToString());

        var answered = await session.CallAsync("motif_set_rationale", ("proposal", proposalId),
            ("rationale", "The gloss is explained here."));
        Assert.False(answered.GetProperty("result").GetProperty("commentsChanged").GetBoolean());
        Assert.False((await session.CallAsync("motif_proposals", ("proposal", proposalId)))
            .GetProperty("result").GetProperty("commentsChanged").GetBoolean());
    }

    [Fact]
    public async Task ShowingAProposalPagesItsOperationsAndNamesTheNextCursor()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "paged-draft"),
            ("label", "A paged draft"), ("rationale", "Many phonemes."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var batched = await session.CallAsync("motif_compose_batch", ("draft", "paged-draft"), ("intents",
            Enumerable.Range(0, 14).Select(i => (object)new
            {
                verb = "compose-author-phoneme", intent = new { name = "Pg" + i, representations = new[] { "pg" + i } },
            }).ToArray()));
        Assert.True(batched.GetProperty("ok").GetBoolean(), batched.ToString());

        var byDefault = (await session.CallAsync("motif_proposals", ("proposal", proposalId))).GetProperty("result");
        Assert.True(byDefault.GetProperty("operations").GetArrayLength() < byDefault.GetProperty("operationTotal").GetInt32());
        Assert.True(byDefault.TryGetProperty("nextCursor", out _));
        var whole = (await session.CallAsync("motif_proposals", ("proposal", proposalId), ("limit", 200))).GetProperty("result");
        Assert.Equal(whole.GetProperty("operationTotal").GetInt32(), whole.GetProperty("operations").GetArrayLength());
        Assert.True(whole.GetProperty("operations").GetArrayLength() >= 14);
        Assert.False(whole.TryGetProperty("operationsTruncated", out _));

        var first = (await session.CallAsync("motif_proposals", ("proposal", proposalId), ("limit", 10))).GetProperty("result");
        Assert.Equal(10, first.GetProperty("operations").GetArrayLength());
        Assert.True(first.GetProperty("operationsTruncated").GetBoolean());
        Assert.True(first.GetProperty("operationTotal").GetInt32() >= 14);
        var next = first.GetProperty("nextCursor").GetString()!;
        Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(next, out var offset));
        Assert.Equal(10, offset);

        var rest = (await session.CallAsync("motif_proposals", ("proposal", proposalId), ("cursor", next), ("limit", 200)))
            .GetProperty("result");
        Assert.Equal(first.GetProperty("operationTotal").GetInt32() - 10, rest.GetProperty("operations").GetArrayLength());
        Assert.False(rest.TryGetProperty("nextCursor", out _));

        var everything = (await session.CallAsync("motif_proposals", ("proposal", proposalId), ("limit", 200)))
            .GetProperty("result");
        Assert.Equal(first.GetProperty("operationTotal").GetInt32(), everything.GetProperty("operations").GetArrayLength());

        string pastTheEnd;
        using (SIL.Motif.Contract.Responses.PageCursorBinding.Begin(SIL.Motif.Contract.Responses.PageCursorBinding.KeyOf("motif_proposals",
            [KeyValuePair.Create("project", project.FwDataPath)])))
            pastTheEnd = SIL.Motif.Contract.Responses.ResultPaging.Cursor(5);
        var standings = (await session.CallAsync("motif_proposals", ("limit", 1), ("cursor", pastTheEnd))).GetProperty("result");
        Assert.Equal(0, standings.GetProperty("proposals").GetArrayLength());
        Assert.True(standings.GetProperty("total").GetInt32() >= 1);
        Assert.Equal(5, standings.GetProperty("offset").GetInt32());

        var refused = await session.Client.CallToolAsync("motif_proposals", new Dictionary<string, object?>
            { ["project"] = project.FwDataPath, ["proposal"] = proposalId, ["cursor"] = "-1" });
        Assert.True(refused.IsError, refused.StructuredContent?.ToString());
    }

    [Fact]
    public async Task TheProposalsListIsPagedAndNamesTheNextCursor()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        for (var i = 0; i < 3; i++)
            await session.CallAsync("motif_start_proposal", ("draft", "listed-" + i), ("label", "L" + i), ("rationale", "r"));

        var first = (await session.CallAsync("motif_proposals", ("limit", 1))).GetProperty("result");

        Assert.Equal(1, first.GetProperty("proposals").GetArrayLength());
        Assert.True(first.GetProperty("total").GetInt32() >= 3);
        Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(first.GetProperty("nextCursor").GetString(), out var offset));
        Assert.Equal(1, offset);
    }

    [Fact]
    public async Task ComposingManyIntentsReturnsEveryIntent()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        await session.CallAsync("motif_start_proposal", ("draft", "bulk"), ("label", "Bulk"), ("rationale", "Many."));

        var batched = (await session.CallAsync("motif_compose_batch", ("draft", "bulk"), ("guide", "GDR-1"), ("intents",
            Enumerable.Range(0, 40).Select(i => (object)new
            {
                verb = "compose-author-phoneme", intent = new { name = "Bk" + i, representations = new[] { "bk" + i } },
            }).ToArray()))).GetProperty("result");

        Assert.Equal(40, batched.GetProperty("intents").GetArrayLength());
        Assert.False(batched.TryGetProperty("intentTotal", out _));
        Assert.True(batched.GetProperty("operationCount").GetInt32() >= 40);
    }

    [Fact]
    public void AJsonDetailFactIsAParsedArrayInTheStructuredContent()
    {
        var refusal = new SIL.Motif.Contract.Commands.Refusal("draft.invalid",
            SIL.Motif.Contract.Responses.FailureReason.Refused, "Two refused.", new Dictionary<string, string>
            {
                ["items"] = "[{\"index\":1,\"reason\":\"a\"},{\"index\":3,\"reason\":\"b\"}]",
                ["environments"] = "[{\"id\":\"e1\"}]",
                ["draftName"] = "[not json detail]",
            });

        var facts = RefusalMapper.ToResult(refusal).StructuredContent!.Value.GetProperty("facts");

        Assert.Equal(JsonValueKind.Array, facts.GetProperty("items").ValueKind);
        Assert.Equal(3, facts.GetProperty("items")[1].GetProperty("index").GetInt32());
        Assert.Equal("e1", facts.GetProperty("environments")[0].GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.String, facts.GetProperty("draftName").ValueKind);
    }

    [Fact]
    public void AnOverlongRefusalIsBoundedInTheModelTextAndTheStructuredContent()
    {
        var message = new string('m', 30_000) + " Next: ask the person.";
        var refusal = new SIL.Motif.Contract.Commands.Refusal("tool.invalid-argument",
            SIL.Motif.Contract.Responses.FailureReason.InvalidArgument, message);

        var text = RefusalMapper.Text(refusal);
        var structured = RefusalMapper.ToResult(refusal).StructuredContent!.Value.GetProperty("message").GetString()!;

        Assert.True(text.Length < 4_000, text.Length.ToString());
        Assert.Contains("chars omitted", text, StringComparison.Ordinal);
        Assert.True(structured.Length < 17_000, structured.Length.ToString());
        Assert.EndsWith("Next: ask the person.", structured, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProposalCommentsNoticeDoesNotRecreateAUseLeaseRemovedAfterTheToolRead()
    {
        using var project = seeded.CopyProject(pristine);
        var store = Path.ChangeExtension(project.FwDataPath, ".motif.db");
        var useLock = store + ".use.lock";
        var intercepted = false;
        var armed = false;
        // Set first: the server runs on its own async flow, which copies the hooks in force when it begins.
        using var _hook1 = CommentsNotice.BeforeReadForTests.Set(path =>
        {
            if (!armed || !SamePath(project.FwDataPath, path)) return;
            Assert.True(File.Exists(useLock));
            File.Delete(useLock);
            intercepted = true;
        });
        await using var session = await Session.StartAsync(project.FwDataPath, new McpLaunchOptions(Profile: "full"));
        var started = await session.CallAsync("motif_start_proposal", ("draft", "lease-notice"),
            ("label", "Lease notice"), ("rationale", "Check the Comments notice read."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var noted = ProposalComments.Add(new AddCommentRequest(project.FwDataPath,
            MotifProductVersion.CurrentText, proposalId, "Please explain this change.", "John"));
        Assert.True(noted.Succeeded, noted.Refusal?.Message);

        Assert.True(File.Exists(useLock));
        var files = CaptureStoreFiles(store);
        Assert.True(files.Remove(useLock));
        var projectBytes = File.ReadAllBytes(project.FwDataPath);
        armed = true;
        {
            var response = await session.CallAsync("motif_proposals", ("proposal", proposalId));
            Assert.True(response.GetProperty("ok").GetBoolean(), response.ToString());
        }

        Assert.True(intercepted);
        Assert.False(File.Exists(useLock));
        AssertStoreFilesUnchanged(store, files);
        Assert.Equal(projectBytes, File.ReadAllBytes(project.FwDataPath));
    }

    [Fact]
    public async Task ProposalCommentsNoticeIgnoresACorruptStoreAfterTheToolRead()
    {
        using var project = seeded.CopyProject(pristine);
        var store = Path.ChangeExtension(project.FwDataPath, ".motif.db");
        var armed = false;
        // Set first: the server runs on its own async flow, which copies the hooks in force when it begins.
        using var _hook2 = CommentsNotice.BeforeReadForTests.Set(path =>
        {
            if (!armed || !SamePath(project.FwDataPath, path)) return;
            File.WriteAllBytes(store, [0x4d, 0x4f, 0x54, 0x49, 0x46]);
        });
        await using var session = await Session.StartAsync(project.FwDataPath, new McpLaunchOptions(Profile: "full"));
        var started = await session.CallAsync("motif_start_proposal", ("draft", "corrupt-notice"),
            ("label", "Corrupt notice"), ("rationale", "Keep the tool result if the notice store is corrupt."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var noted = ProposalComments.Add(new AddCommentRequest(project.FwDataPath,
            MotifProductVersion.CurrentText, proposalId, "Please explain this change.", "John"));
        Assert.True(noted.Succeeded, noted.Refusal?.Message);

        armed = true;
        {
            var response = await session.CallAsync("motif_proposals", ("proposal", proposalId));
            Assert.True(response.GetProperty("ok").GetBoolean(), response.ToString());
            Assert.DoesNotContain("left a Comment", response.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnAgentAddsAnAttributedCommentWhichDoesNotRaiseTheFlagAndCannotBeEditedOrDeletedByTool()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "agent-comment-draft"),
            ("label", "An agent comment draft"), ("rationale", "Why this draft exists."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;

        var added = await session.CallAsync("motif_add_comment", ("proposal", proposalId),
            ("comment", "Checked the gloss."), ("author", "Claude (Opus 5.5)"));
        Assert.True(added.GetProperty("ok").GetBoolean(), added.ToString());
        Assert.False(added.GetProperty("result").GetProperty("commentsChanged").GetBoolean());

        var comment = (await session.CallAsync("motif_proposals", ("proposal", proposalId)))
            .GetProperty("result").GetProperty("comments")[0];
        Assert.Equal("Claude (Opus 5.5)", comment.GetProperty("authorLabel").GetString());
        Assert.Equal("Checked the gloss.", comment.GetProperty("markdown").GetString());
    }

    [Fact]
    public async Task FinalizeOverMcpRefusesWithoutABlackRecordAndTheToolSetsOne()
    {
        using var project = seeded.RestoreBaselineProject(pristine);
        using (var cache = SIL.Motif.Host.LcmUtils.FwDataProjectLoader.AdoptPrivateProject(
                   new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadCache(project.FwDataPath)))
        {
            SIL.Motif.LiveHost.Issues.MotifIssueSchema.Create(cache);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache, project.FwDataPath);
        }
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "black-draft"),
            ("label", "A gloss"), ("rationale", "Why this draft exists."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var lexicon = await session.CallAsync("motif_query", ("from", "entries"), ("where", "form is " + SeededProject.FirstForm), ("select", "+senses"));
        var sense = lexicon.GetProperty("result").GetProperty("rows")[0].GetProperty("senses")[0];
        await session.CallAsync("motif_set_gloss", ("draft", "black-draft"), ("sense", sense.GetProperty("id").GetString()!),
            ("ws", lexicon.GetProperty("result").GetProperty("glossWs").GetString()!), ("text", "gloss-black"), ("guide", "GDR-1"));

        var refused = await session.Client.CallToolAsync("motif_finalize_proposal",
            new Dictionary<string, object?> { ["draft"] = "black-draft", ["project"] = project.FwDataPath });
        var bad = await session.Client.CallToolAsync("motif_proposal_black", new Dictionary<string, object?>
        {
            ["proposal_id"] = proposalId, ["not_applicable"] = "bug-fix", ["reason"] = "Wrong gloss", ["project"] = project.FwDataPath,
        });
        var set = await session.CallAsync("motif_proposal_black", ("proposal_id", proposalId),
            ("not_applicable", "glosses"), ("reason", "Corrects one gloss"));
        var finalized = await session.CallAsync("motif_finalize_proposal", ("draft", "black-draft"));

        Assert.True(refused.IsError);
        Assert.Contains("proposal.black-record-missing", ((TextContentBlock)refused.Content[0]).Text, StringComparison.Ordinal);
        Assert.True(bad.IsError);
        Assert.Contains("proposal.black-record-invalid", ((TextContentBlock)bad.Content[0]).Text, StringComparison.Ordinal);
        Assert.Equal("glosses", set.GetProperty("result").GetProperty("record").GetProperty("category").GetString());
        Assert.True(finalized.GetProperty("result").GetProperty("itemFiled").GetBoolean());
        Assert.StartsWith("BI-", finalized.GetProperty("result").GetProperty("trackedBy").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentIsToldTheFindingsOfItsRationaleAndCommentAndFinalizeRefusesUntilTheRationaleIsClean()
    {
        using var project = seeded.RestoreBaselineProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "full");
        var started = await session.CallAsync("motif_start_proposal", ("draft", "findings-draft"),
            ("label", "A findings draft"), ("rationale", "Why this draft exists."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var lexicon = await session.CallAsync("motif_query", ("from", "entries"), ("where", "form is " + SeededProject.FirstForm), ("select", "+senses"));
        var sense = lexicon.GetProperty("result").GetProperty("rows")[0].GetProperty("senses")[0];
        await session.CallAsync("motif_set_gloss", ("draft", "findings-draft"), ("sense", sense.GetProperty("id").GetString()!),
            ("ws", lexicon.GetProperty("result").GetProperty("glossWs").GetString()!), ("text", "gloss-2"), ("guide", "GDR-1"));

        var written = await session.CallAsync("motif_set_rationale", ("proposal", proposalId),
            ("rationale", "The form [text-1]{ws=qaa-x-unknown} is new."));
        var commented = await session.CallAsync("motif_add_comment", ("proposal", proposalId),
            ("comment", "The form [text-1]{ws=qaa-x-unknown} is new."), ("author", "agent-1"));
        var refused = await session.Client.CallToolAsync("motif_finalize_proposal",
            new Dictionary<string, object?> { ["draft"] = "findings-draft", ["project"] = project.FwDataPath });

        Assert.True(written.GetProperty("ok").GetBoolean(), written.ToString());
        Assert.Equal("fwmd.ws.unknown",
            written.GetProperty("result").GetProperty("findings")[0].GetProperty("id").GetString());
        Assert.Contains("Finalize is refused", written.GetProperty("next").GetString(), StringComparison.Ordinal);
        Assert.True(commented.GetProperty("ok").GetBoolean(), commented.ToString());
        Assert.NotEqual(0, commented.GetProperty("result").GetProperty("findings").GetArrayLength());
        Assert.True(refused.IsError);
        Assert.Contains("proposal.rationale-findings", ((TextContentBlock)refused.Content[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryWordParsesAWordWithADraftsChangesAndNamesTheDraftItTracedAgainst()
    {
        using var project = seeded.RestoreCorpusBaselineProject(pristine);
        await using var runner = new InProcessRunnerLauncher(
            new JobRunnerLaunchOptions(project.ManagedRoot, FakeParser.ExecutablePath));
        await using var session = await Session.StartAsync(project.FwDataPath, new McpLaunchOptions(Profile: "full", Runner: runner));
        var word = SeededProject.AnalysedWordForm;

        var started = await session.CallAsync("motif_start_proposal", ("draft", "try-draft"), ("label", "Try draft"),
            ("rationale", "Trace a word with the Draft's changes."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var lexicon = await session.CallAsync("motif_query", ("from", "entries"), ("where", "form is " + SeededProject.FirstForm), ("select", "+senses"));
        var sense = lexicon.GetProperty("result").GetProperty("rows")[0].GetProperty("senses")[0];
        await session.CallAsync("motif_set_gloss", ("draft", "try-draft"), ("sense", sense.GetProperty("id").GetString()!),
            ("ws", lexicon.GetProperty("result").GetProperty("glossWs").GetString()!), ("text", "traced gloss"));
        var trial = await session.CallAsync("motif_trial", ("proposal", proposalId));
        Assert.True(trial.GetProperty("ok").GetBoolean(), trial.ToString());

        var baseline = (await session.CallAsync("motif_explain", ("word", word), ("show", "steps"))).GetProperty("result");
        Assert.False(baseline.GetProperty("parsed").GetBoolean(), baseline.ToString());
        Assert.Equal("baseline", baseline.GetProperty("tracedAgainst").GetString());

        // The Trial's copy is where the Draft's changes live; let the fake parser accept the word only there.
        var scratchRoot = SIL.Motif.Worker.Jobs.TrialScratchPath.ForJob(
            trial.GetProperty("result").GetProperty("pins").GetProperty("trialJobId").GetString()!);
        using var scratchCleanup = new ScratchDirectoryCleanup(scratchRoot);
        var scratch = SIL.Motif.Worker.Jobs.TrialScratchPath.ProjectFile(scratchRoot);
        Assert.NotNull(scratch);
        FakeParser.Behave(Path.GetDirectoryName(scratch)!, FakeParser.TraceBehavior(word, "draft-sig", "DraftRule"));

        var traced = await session.CallAsync("motif_explain", ("word", word), ("show", "steps"), ("at", proposalId));
        Assert.True(traced.GetProperty("ok").GetBoolean(), traced.ToString());
        Assert.True(traced.GetProperty("result").GetProperty("parsed").GetBoolean(), traced.ToString());
        Assert.Contains(proposalId, traced.GetProperty("result").GetProperty("tracedAgainst").GetString());
        var still = (await session.CallAsync("motif_explain", ("word", word), ("show", "steps"))).GetProperty("result");
        Assert.False(still.GetProperty("parsed").GetBoolean());

        var detailed = traced.GetProperty("result");
        Assert.Equal(word, detailed.GetProperty("word").GetString());
        Assert.True(detailed.TryGetProperty("nodes", out _), "the steps answer retains bounded diagnostic nodes");
        Assert.False(detailed.TryGetProperty("diagnosticJson", out _));

        var unknown = await session.Client.CallToolAsync("motif_explain", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, ["word"] = word, ["show"] = "steps", ["at"] = "AAAAAAAAAAAAAAAAAAAAAA",
        });
        Assert.True(unknown.IsError);
        var text = ((TextContentBlock)unknown.Content[0]).Text;
        Assert.Contains("proposal.not-found", text);

        var malformed = await session.Client.CallToolAsync("motif_explain", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, ["word"] = word, ["show"] = "steps", ["at"] = "proposal/does-not-exist",
        });
        Assert.True(malformed.IsError);
        var malformedText = ((TextContentBlock)malformed.Content[0]).Text;
        Assert.Contains("proposal.invalid-id", malformedText);
        Assert.Contains("is not a Proposal id", malformedText);
    }

    [Fact]
    public async Task ExplainLoadReadsASavedTraceEvenThoughTheSessionHasAProject()
    {
        var (_, session) = await seeded.GetReadOnlyNoBaselineAsync(pristine);
        var saved = MachineScope.Scratch("motif-out", "saved-trace-" + Guid.NewGuid().ToString("N") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        try
        {
            File.WriteAllText(saved, """
                {"schema":"pangloss.trace-details","schemaVersion":7,"word":"word",
                 "search":{"completed":true,"capped":false,"timedOut":false,"invalidShape":false,"elapsedNs":2},
                 "result":{"signature":"","guessed":false,"analyses":[]},"categories":{},
                 "trace":{"type":"WordAnalysis","children":[{"type":"Failed","failureReason":"PartialParse","children":[]}]}}
                """);

            var loaded = (await session.CallAsync("motif_explain", ("load", saved))).GetProperty("result");

            Assert.Equal("word", loaded.GetProperty("word").GetString());
        }
        finally
        {
            if (File.Exists(saved)) File.Delete(saved);
        }
    }

    [Fact]
    public async Task ATrialCalledWithAProgressTokenSaysHowFarItsParseIs()
    {
        using var interval = TestPoints.StatusIntervalMilliseconds.Set(1);
        using var project = seeded.RestoreCorpusBaselineProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(project.ManagedRoot, "progress-parser"));
        // Each word takes a while, so the count is said while the parse runs.
        FakeParser.BehaveBesideExecutable(parser, new { streamProgress = true, delayMilliseconds = 200 });
        await using var runner = new InProcessRunnerLauncher(new JobRunnerLaunchOptions(project.ManagedRoot, parser));
        await using var session = await Session.StartAsync(project.FwDataPath,
            new McpLaunchOptions(Profile: "full", Runner: runner));
        var started = await session.CallAsync("motif_start_proposal", ("draft", "progress-draft"),
            ("label", "Watch a Trial"), ("rationale", "A long call says where it is."));
        var sense = (await session.CallAsync("motif_query", ("from", "entries"),
            ("where", "form is " + SeededProject.FirstForm), ("select", "+senses"))).GetProperty("result");
        await session.CallAsync("motif_set_gloss", ("draft", "progress-draft"),
            ("sense", sense.GetProperty("rows")[0].GetProperty("senses")[0].GetProperty("id").GetString()!),
            ("ws", sense.GetProperty("glossWs").GetString()!), ("text", "watched gloss"));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        var said = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var trial = await session.Client.CallToolAsync("motif_trial", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath,
            ["proposal"] = proposalId,
        }, new StatusLines(message =>
        {
            if (message.EndsWith("words parsed.", StringComparison.Ordinal)) said.TrySetResult(message);
        }));

        Assert.True(trial.IsError != true, ((TextContentBlock)trial.Content[0]).Text);
        await Wait.Bound(said.Task, "a line saying how many words are parsed");
    }

    private sealed class StatusLines(Action<string> heard) : IProgress<ModelContextProtocol.ProgressNotificationValue>
    {
        public void Report(ModelContextProtocol.ProgressNotificationValue value) => heard(value.Message ?? string.Empty);
    }

    [Fact]
    public async Task AnAgentMeasuresADraftBeforeFinalizingItsUnchangedContent()
    {
        using var project = seeded.RestoreCorpusBaselineProject(pristine);
        var callLogDirectory = Path.Combine(project.ManagedRoot, "calls");
        await using var runner = new InProcessRunnerLauncher(
            new JobRunnerLaunchOptions(project.ManagedRoot, FakeParser.ExecutablePath));
        await using var session = await Session.StartAsync(project.FwDataPath,
            new McpLaunchOptions(Profile: "full", Runner: runner, Calls: new SIL.Motif.Host.CallLog(callLogDirectory)));
        var client = session.Client;

        var listed = await client.ListToolsAsync();
        Assert.Contains(listed, tool => tool.Name == "motif_query");
        Assert.DoesNotContain(listed, tool => tool.Name.Contains("apply"));

        var morphTypes = await session.CallAsync("motif_query", ("from", "objects"), ("where", "class is morph_type"));
        Assert.True(morphTypes.GetProperty("result").GetProperty("total").GetInt32() > 0);

        var lexicon = await session.CallAsync("motif_query", ("from", "entries"), ("where", "form is " + SeededProject.FirstForm), ("select", "+senses"));
        var entry = lexicon.GetProperty("result").GetProperty("rows")[0];
        var sense = entry.GetProperty("senses")[0];
        Assert.Equal(SeededProject.FirstGloss, sense.GetProperty("gloss").GetString());

        var started = await session.CallAsync("motif_start_proposal", ("draft", "gloss-fix"), ("label", "Reword the first gloss"),
            ("rationale", "The seeded gloss reads awkwardly."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;

        var glossed = await session.CallAsync("motif_set_gloss", ("draft", "gloss-fix"),
            ("sense", sense.GetProperty("id").GetString()!), ("ws", lexicon.GetProperty("result").GetProperty("glossWs").GetString()!),
            ("text", "reworded gloss"));
        Assert.Equal(1, glossed.GetProperty("result").GetProperty("operationCount").GetInt32());

        var dryRun = await session.CallAsync("motif_dry_run", ("proposal", proposalId));
        Assert.True(dryRun.GetProperty("ok").GetBoolean(), dryRun.ToString());
        Assert.True(dryRun.GetProperty("result").GetProperty("evidenceCurrent").GetBoolean());

        var trial = await session.CallAsync("motif_trial", ("proposal", proposalId));
        Assert.True(trial.GetProperty("ok").GetBoolean(), trial.ToString());
        var evidence = trial.GetProperty("result");
        Assert.NotEqual("historical", evidence.GetProperty("freshness").GetProperty("relation").GetString());
        Assert.True(evidence.GetProperty("counts").TryGetProperty("flags", out _));
        var noted = SIL.Motif.Commands.ProposalComments.Add(new SIL.Motif.Commands.Requests.AddCommentRequest(
            project.FwDataPath, SIL.Motif.Host.MotifProductVersion.CurrentText, proposalId, "Check the other gloss too.", "John"));
        Assert.True(noted.Succeeded, noted.Refusal?.Message);
        var dryRunAgain = await session.CallAsync("motif_dry_run", ("proposal", proposalId));
        Assert.True(dryRunAgain.GetProperty("result").GetProperty("commentsChanged").GetBoolean(), dryRunAgain.ToString());
        Assert.Contains("left a Comment", dryRunAgain.GetProperty("next").GetString(), StringComparison.Ordinal);
        var trialAgain = await session.CallAsync("motif_trial", ("proposal", proposalId));
        Assert.Equal("report", trialAgain.GetProperty("result").GetProperty("state").GetString());

        var operationId = glossed.GetProperty("result").GetProperty("operationId").GetString()!;
        await session.CallAsync("motif_remove_operations", ("draft", "gloss-fix"),
            ("operation_ids", new[] { operationId }));
        await session.CallAsync("motif_set_gloss", ("draft", "gloss-fix"),
            ("sense", sense.GetProperty("id").GetString()!), ("ws", lexicon.GetProperty("result").GetProperty("glossWs").GetString()!),
            ("text", "revised gloss"));
        var oldDryRun = await session.CallAsync("motif_dry_run", ("proposal", proposalId),
            ("job", dryRun.GetProperty("result").GetProperty("job").GetString()));
        Assert.False(oldDryRun.GetProperty("result").GetProperty("evidenceCurrent").GetBoolean());
        var oldTrial = await session.CallAsync("motif_trial", ("proposal", proposalId),
            ("job", evidence.GetProperty("pins").GetProperty("trialJobId").GetString()));
        Assert.Equal(evidence.GetProperty("pins").GetProperty("intentDigest").GetString(),
            oldTrial.GetProperty("result").GetProperty("pins").GetProperty("intentDigest").GetString());
        dryRun = await session.CallAsync("motif_dry_run", ("proposal", proposalId));
        trial = await session.CallAsync("motif_trial", ("proposal", proposalId));
        var revisedEvidence = trial.GetProperty("result");
        Assert.NotEqual(evidence.GetProperty("pins").GetProperty("intentDigest").GetString(), revisedEvidence.GetProperty("pins").GetProperty("intentDigest").GetString());
        Assert.NotEqual("historical", revisedEvidence.GetProperty("freshness").GetProperty("relation").GetString());
        evidence = revisedEvidence;

        await session.CallAsync("motif_proposal_black", ("proposal_id", proposalId), ("rung", 1), ("section", "test fixture"));
        var finished = await session.CallAsync("motif_finalize_proposal", ("draft", "gloss-fix"));
        Assert.Equal(proposalId, finished.GetProperty("result").GetProperty("proposalId").GetString());
        var retainedDryRun = await session.CallAsync("motif_dry_run", ("proposal", proposalId),
            ("job", dryRun.GetProperty("result").GetProperty("job").GetString()));
        Assert.True(retainedDryRun.GetProperty("result").GetProperty("evidenceCurrent").GetBoolean());
        var retainedTrial = await session.CallAsync("motif_trial", ("proposal", proposalId),
            ("job", evidence.GetProperty("pins").GetProperty("trialJobId").GetString()));
        Assert.NotEqual("historical", retainedTrial.GetProperty("result").GetProperty("freshness").GetProperty("relation").GetString());
        var proposals = await session.CallAsync("motif_proposals");
        Assert.Single(proposals.GetProperty("result").GetProperty("proposals").EnumerateArray());

        var activity = await session.CallAsync("motif_activity");
        var result = activity.GetProperty("result");
        Assert.True(result.GetProperty("calls").GetProperty("total").GetInt32() >= 8);
        var calls = result.GetProperty("calls");
        Assert.Equal(JsonValueKind.Object, calls.GetProperty("byTool").ValueKind);
        Assert.Equal(JsonValueKind.Object, calls.GetProperty("refusalsByCode").ValueKind);
        Assert.True(calls.GetProperty("followedNext").GetInt32() + calls.GetProperty("ignoredNext").GetInt32() >= 1);
        Assert.Contains(result.GetProperty("proposals").GetProperty("proposals").EnumerateArray(),
            item => item.GetProperty("proposalId").GetString() == proposalId);
        Assert.NotEmpty(result.GetProperty("jobs").EnumerateArray());
        Assert.True(Directory.GetFiles(callLogDirectory, "calls-*.jsonl").SelectMany(File.ReadAllLines).Count() >= 8);
    }

    [Theory]
    [InlineData("objects")]
    [InlineData("entries")]
    public async Task AReadBeforeAnyBaselineIsAToolErrorThatSaysHowToTakeOne(string subject)
    {
        var (project, session) = await seeded.GetReadOnlyNoBaselineAsync(pristine);

        var result = await session.Client.CallToolAsync("motif_query",
            new Dictionary<string, object?> { ["project"] = project.FwDataPath, ["from"] = subject });

        Assert.True(result.IsError);
        var text = ((TextContentBlock)result.Content[0]).Text;
        Assert.Contains("state-unavailable", text);
        Assert.Contains("baseline capture", text);
    }

    [Fact]
    public async Task TheBuiltCliListsToolsAndServesAReadOverStdio()
    {
        using var project = seeded.RestoreBaselineProject(pristine);
        var serverErrors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            EnvironmentVariables = new Dictionary<string, string?>
            {
                [MotifSettings.WorkerRoot] = project.ManagedRoot,
            },
            Name = "motif process regression",
            Command = BuildOutput.Cli,
            Arguments = ["mcp"],
            WorkingDirectory = project.ManagedRoot,
            StandardErrorLines = serverErrors.Enqueue,
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        Assert.NotEmpty(tools);
        Assert.Contains(tools, tool => tool.Name == "motif_query");
        Assert.Equal("Work on Open Requests", Assert.Single(await client.ListPromptsAsync()).Title);

        var result = await client.CallToolAsync("motif_query", new Dictionary<string, object?> { ["project"] = project.FwDataPath, ["from"] = "objects", ["where"] = "class is phoneme" });
        Assert.True(result.IsError != true, string.Join(Environment.NewLine, serverErrors));
        Assert.True(result.StructuredContent!.Value.GetProperty("ok").GetBoolean());
        Assert.True(result.StructuredContent.Value.GetProperty("result").TryGetProperty("total", out _));
    }

    [Fact]
    public async Task AProfileThatRenamesAndHidesToolsChangesWhatTheClientSees()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "lean");

        var names = (await session.Client.ListToolsAsync()).Select(tool => tool.Name).ToList();

        Assert.Equal(8, names.Count);
        Assert.Contains("motif_new_proposal", names);
        Assert.DoesNotContain("motif_start_proposal", names);
        Assert.Null(session.Client.ServerInstructions);
    }

    [Fact]
    public async Task AReadOutOutsideTheAllowedRootsIsRefusedAndForceKeepsAForeignFile()
    {
        using var project = seeded.CopyProject(pristine);
        var folder = MachineScope.Scratch("motif-out", "motif-mcp-out-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "motif-mcp-out-" + Guid.NewGuid().ToString("N") + ".json");
        Directory.CreateDirectory(folder);
        try
        {
            await using var session = await seeded.BindSharedAsync(project.FwDataPath, "parsimony-experimental");
            async Task<(bool IsError, string Code)> Call(string path, bool force)
            {
                var result = await session.Client.CallToolAsync("motif_parsimony_measures", new Dictionary<string, object?>
                    { ["project"] = project.FwDataPath, ["out"] = path, ["force"] = force });
                return (result.IsError == true, result.IsError == true ? result.StructuredContent!.Value.GetProperty("code").GetString()! : "");
            }

            Assert.Equal((true, RefusalCodes.ReadOutOutsideAllowedRoots), await Call(outside, false));
            Assert.False(File.Exists(outside));
            // The project does not exist, so reading it first would answer that instead.
            var unread = await session.Client.CallToolAsync("motif_parsimony_measures", new Dictionary<string, object?>
                { ["project"] = "absent.fwdata", ["out"] = outside });
            Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, unread.StructuredContent!.Value.GetProperty("code").GetString());
            Assert.Equal((true, RefusalCodes.ReadOutOutsideAllowedRoots), await Call(Path.Combine(folder, "..", "..", "..", "motif-escape.json"), false));
            var foreign = Path.Combine(folder, "foreign.json");
            File.WriteAllText(foreign, "mine");
            Assert.Equal((true, RefusalCodes.ReadOutNotMotifFile), await Call(foreign, true));
            Assert.Equal("mine", File.ReadAllText(foreign));
            var own = Path.Combine(folder, "own.json");
            Assert.Equal((false, ""), await Call(own, false));
            Assert.Equal((false, ""), await Call(own, true));
        }
        finally
        {
            Directory.Delete(folder, true);
            if (File.Exists(outside)) File.Delete(outside);
        }
    }

    [Fact]
    public async Task ExperimentalParsimonyToolsAndResourceUseTheSharedCommandHandlers()
    {
        using var project = seeded.CopyProject(pristine);
        var prohibitionId = CreateAllomorphProhibition(project);
        var slotId = CreateAffixSlot(project);
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(project.FwDataPath), project.ManagedRoot).Succeeded);
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(project.ManagedRoot, "parsimony-parser"));
        FakeParser.WriteFactsFixture(parserPath, new { prohibitions = Array.Empty<object>() });
        await using var runner = new InProcessRunnerLauncher(
            new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), parserPath));
        await using var session = await Session.StartAsync(project.FwDataPath, new McpLaunchOptions(
            Profile: "parsimony-experimental", Runner: runner));

        var resources = await session.Client.ListResourcesAsync();
        Assert.Contains(resources, resource => resource.Uri == "motif://parsimony/measures");
        var resource = await session.Client.ReadResourceAsync("motif://parsimony/measures");
        // The resource is the whole catalog; the tool pages it.
        var whole = new SIL.Motif.Contract.Parsimony.ParsimonyMeasureCatalogResponse(SIL.Motif.Contract.Parsimony.MeasureCatalog.MeasureSetVersion,
            SIL.Motif.Contract.Parsimony.MeasureCatalog.All);
        Assert.Equal(ProjectionJson.Serialize(whole), Assert.IsType<TextResourceContents>(
            Assert.Single(resource.Contents)).Text);

        var catalog = await session.CallAsync("motif_parsimony_measures", ("limit", 3));
        Assert.True(catalog.GetProperty("result").GetProperty("measures").GetArrayLength() > 0);
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = cursor is null
                ? catalog
                : await session.CallAsync("motif_parsimony_measures", ("limit", 3), ("cursor", cursor));
            var result = page.GetProperty("result");
            Assert.Equal(whole.Measures.Count, result.GetProperty("measuresTotal").GetInt32());
            seen.AddRange(result.GetProperty("measures").EnumerateArray().Select(row => row.GetProperty("id").GetString()!));
            cursor = result.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor is not null);
        Assert.Equal(whole.Measures.Select(measure => measure.Id), seen);
        var run = await session.CallAsync("motif_run_parsimony_measure", ("measure_id", "P-adhoc-duplicate"),
            ("evidence_scope", "project-approved"), ("wait_seconds", 120));
        Assert.True(run.GetProperty("ok").GetBoolean(), run.ToString());
        var report = run.GetProperty("result");
        var all = await session.CallAsync("motif_run_parsimony_measure", ("measure_id", "all"),
            ("evidence_scope", "project-approved"), ("wait_seconds", 120));
        Assert.True(all.GetProperty("ok").GetBoolean(), all.ToString());
        var allReports = all.GetProperty("result").GetProperty("reports").EnumerateArray().ToArray();
        Assert.Equal(SIL.Motif.Host.Parsimony.ParsimonyAdmission.SupportedMeasureIds().Count, allReports.Length);
        Assert.Single(allReports.Select(item => item.GetProperty("inputs").GetProperty("bundleId").GetString())
            .Distinct());

        await session.CallAsync("motif_start_proposal", ("draft", "slot-edit"),
            ("label", "Make one affix slot optional"), ("rationale", "This is a Draft-only check."));
        var slotEdit = await session.CallAsync("motif_edit_affix_slot", ("draft", "slot-edit"),
            ("target", slotId.Value), ("expected_optional", false), ("optional", true));
        var slotOperation = Assert.Single(slotEdit.GetProperty("result").GetProperty("operations").EnumerateArray());
        Assert.Equal("grammar/moInflAffixSlot/setOptional", slotOperation.GetProperty("kind").GetString());
        Assert.Equal(1, slotEdit.GetProperty("result").GetProperty("operationCount").GetInt32());
        Assert.StartsWith("Draft now has 1 change.", slotEdit.GetProperty("next").GetString(), StringComparison.Ordinal);

        await session.CallAsync("motif_start_proposal", ("draft", "slot-rename"),
            ("label", "Rename one affix slot"), ("rationale", "This is a Draft-only check."));
        var slotRename = await session.CallAsync("motif_edit_affix_slot", ("draft", "slot-rename"),
            ("target", slotId.Value), ("writing_system", "en"), ("expected_name", "MCP slot"), ("name", "Renamed slot"));
        var renameOperation = Assert.Single(slotRename.GetProperty("result").GetProperty("operations").EnumerateArray());
        Assert.Equal("grammar/moInflAffixSlot/setName", renameOperation.GetProperty("kind").GetString());

        var oneSided = await session.Client.CallToolAsync("motif_edit_affix_slot", new Dictionary<string, object?>
        {
            ["project"] = session.ProjectPath, ["draft"] = "slot-rename", ["target"] = slotId.Value, ["optional"] = true,
        });
        Assert.True(oneSided.IsError);
        Assert.Contains("expectedOptional", ((TextContentBlock)oneSided.Content[0]).Text);

        await session.CallAsync("motif_start_proposal", ("draft", "slot-create"),
            ("label", "Add a category-owned slot"), ("rationale", "The affix needs a new position class."));
        var createdSlot = await session.CallAsync("motif_add_affix_slot", ("draft", "slot-create"),
            ("category", CanonicalId.FromGuid(project.Seed.PartOfSpeechId).Value),
            ("name", "MCP authored slot"), ("ws", "en"), ("optional", false));
        var createdOperations = createdSlot.GetProperty("result").GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(3, createdSlot.GetProperty("result").GetProperty("operationCount").GetInt32());
        Assert.Contains(createdOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/partOfSpeech/createAffixSlots" &&
            operation.GetProperty("entityId").GetString() is not null);
        Assert.Contains(createdOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moInflAffixSlot/setName");
        Assert.Contains(createdOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moInflAffixSlot/setOptional");

        var createdSlotId = createdOperations.Single(operation =>
            operation.GetProperty("kind").GetString() == "grammar/partOfSpeech/createAffixSlots")
            .GetProperty("entityId").GetString()!;
        var template = await session.CallAsync("motif_add_affix_template", ("draft", "slot-create"),
            ("category", CanonicalId.FromGuid(project.Seed.PartOfSpeechId).Value),
            ("name", "MCP alternative template"), ("ws", "en"),
            ("prefix_slots", Array.Empty<string>()), ("suffix_slots", new[] { createdSlotId }), ("final", false));
        var templateOperations = template.GetProperty("result").GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(7, template.GetProperty("result").GetProperty("operationCount").GetInt32());
        Assert.Contains(templateOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/partOfSpeech/createAffixTemplates");
        Assert.Contains(templateOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moInflAffixTemplate/setName");
        Assert.Contains(templateOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moInflAffixTemplate/setFinal");
        Assert.Contains(templateOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/moInflAffixTemplate/addRefSuffixSlots");

        await session.CallAsync("motif_start_proposal", ("draft", "disable-adhoc"),
            ("label", "Disable one duplicate rule"), ("rationale", "This is a Draft-only check."));
        var staged = await session.CallAsync("motif_edit_adhoc_prohibition", ("draft", "disable-adhoc"),
            ("target", prohibitionId.Value), ("expected_disabled", false), ("disabled", true));
        var operation = Assert.Single(staged.GetProperty("result").GetProperty("operations").EnumerateArray());
        Assert.Equal("grammar/moAdhocProhib/setDisabled", operation.GetProperty("kind").GetString());
        using var saved = new FwDataProjectLoader().LoadCache(project.FwDataPath);
        Assert.False(((IMoAdhocProhib)saved.ServiceLocator.GetInstance<ICmObjectRepository>()
            .GetObject(prohibitionId.ToGuid())).Disabled);
        Assert.False(((IMoInflAffixSlot)saved.ServiceLocator.GetInstance<ICmObjectRepository>()
            .GetObject(slotId.ToGuid())).Optional);
    }

    [Fact]
    public async Task ExperimentalDispositionToolsStageMeasuredChangesWithoutApplyingThem()
    {
        using var project = seeded.CopyProject(pristine);
        var savedDispositions = SeedSavedDispositions(project);
        var duplicateRules = CreateDuplicateAllomorphProhibitions(project);
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(project.FwDataPath), project.ManagedRoot).Succeeded);
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(project.ManagedRoot, "disposition-parser"));
        var primary = project.Seed.FirstLexemeFormId.ToString("D").ToLowerInvariant();
        var other = project.Seed.SecondLexemeFormId.ToString("D").ToLowerInvariant();
        FakeParser.WriteFactsFixture(parserPath, new
        {
            prohibitions = new[]
            {
                Prohibition(duplicateRules[0].ToGuid().ToString("D").ToLowerInvariant(), primary, other),
                Prohibition(duplicateRules[1].ToGuid().ToString("D").ToLowerInvariant(), primary, other),
            },
        });
        await using var runner = new InProcessRunnerLauncher(
            new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), parserPath));
        await using var session = await Session.StartAsync(project.FwDataPath, new McpLaunchOptions(
            Profile: "parsimony-experimental", Runner: runner));
        var projectHash = HashProject(project.FwDataPath);

        const string draftName = "mcp-disposition-round-trip";
        var started = await session.CallAsync("motif_start_proposal", ("draft", draftName),
            ("label", "Review measured dispositions"), ("rationale", "Keep these choices in a Draft."));
        var proposalId = started.GetProperty("result").GetProperty("proposalId").GetString()!;
        AssertDraftComposers(project.FwDataPath, draftName, proposalId, []);
        AssertProjectUnchanged(project, projectHash, savedDispositions);

        var measure = await session.CallAsync("motif_run_parsimony_measure", ("measure_id", "P-adhoc-duplicate"),
            ("evidence_scope", "project-approved"), ("wait_seconds", 120));
        Assert.True(measure.GetProperty("ok").GetBoolean(), measure.ToString());
        var report = measure.GetProperty("result");
        var finding = Assert.Single(report.GetProperty("findings").EnumerateArray());
        var findingId = finding.GetProperty("findingId").GetString()!;
        var reportId = report.GetProperty("reportId").GetString()!;
        AssertDraftComposers(project.FwDataPath, draftName, proposalId, []);
        AssertProjectUnchanged(project, projectHash, savedDispositions);

        var recordTypes = await session.CallAsync("motif_parsimony_record_types");
        var recordTypeId = Assert.Single(recordTypes.GetProperty("result").GetProperty("recordTypes")
            .EnumerateArray()).GetProperty("id").GetString()!;
        var disposed = await session.CallAsync("motif_dispose_parsimony_finding",
            ("report_id", reportId), ("finding_id", findingId), ("disposition", "defer"),
            ("record_type_id", recordTypeId), ("draft", draftName), ("reason", "Compare the exact rules first."));
        Assert.Equal("RecordParsimonyDisposition", disposed.GetProperty("result").GetProperty("composerName").GetString());
        var afterDispose = AssertDraftComposers(project.FwDataPath, draftName, proposalId,
            ["RecordParsimonyDisposition"]);
        var disposalInput = afterDispose[0];
        Assert.Equal("defer", disposalInput.GetProperty("disposition").GetString());
        var measuredObjectId = CanonicalId.FromGuid(Guid.Parse(findingId["P-adhoc-duplicate:".Length..])).Value;
        Assert.Equal(measuredObjectId,
            disposalInput.GetProperty("subject").GetProperty("object").GetProperty("id").GetString());
        AssertProjectUnchanged(project, projectHash, savedDispositions);

        var revised = await session.CallAsync("motif_revise_parsimony_disposition", ("draft", draftName),
            ("record_id", savedDispositions.ToRevise.RecordId),
            ("expected_heads", new[] { new
            {
                revisionId = savedDispositions.ToRevise.Head.RevisionId,
                contentDigest = savedDispositions.ToRevise.Head.ContentDigest,
            } }),
            ("disposition", "defer"), ("reason", "The evidence needs another check."));
        Assert.Equal("ReviseParsimonyDisposition", revised.GetProperty("result").GetProperty("composerName").GetString());
        var afterRevision = AssertDraftComposers(project.FwDataPath, draftName, proposalId,
            ["RecordParsimonyDisposition", "ReviseParsimonyDisposition"]);
        var revisionInput = afterRevision[1];
        Assert.Equal(savedDispositions.ToRevise.RecordId, revisionInput.GetProperty("recordId").GetString());
        Assert.Equal("defer", revisionInput.GetProperty("disposition").GetString());
        Assert.Equal("The evidence needs another check.", revisionInput.GetProperty("reason").GetString());
        AssertProjectUnchanged(project, projectHash, savedDispositions);

        var retracted = await session.CallAsync("motif_retract_parsimony_disposition", ("draft", draftName),
            ("record_id", savedDispositions.ToRetract.RecordId),
            ("expected_heads", new[] { new
            {
                revisionId = savedDispositions.ToRetract.Head.RevisionId,
                contentDigest = savedDispositions.ToRetract.Head.ContentDigest,
            } }));
        Assert.Equal("RetractParsimonyDisposition", retracted.GetProperty("result").GetProperty("composerName").GetString());
        var afterRetraction = AssertDraftComposers(project.FwDataPath, draftName, proposalId,
            ["RecordParsimonyDisposition", "ReviseParsimonyDisposition", "RetractParsimonyDisposition"]);
        Assert.Equal(savedDispositions.ToRetract.RecordId, afterRetraction[2].GetProperty("recordId").GetString());
        Assert.Equal(savedDispositions.ToRetract.Head.RevisionId,
            afterRetraction[2].GetProperty("expectedHeads")[0].GetProperty("revisionId").GetString());
        // Verify MCP stores the real caller identity (not a bare placeholder) on Agent Rulings.
        string projectGuid;
        using (var read = new FwDataProjectLoader().LoadPrivateCache(project.FwDataPath))
            projectGuid = CanonicalId.FromGuid(read.LangProject.Guid).Value;
        var draftJson = ProjectStoreCommand.Run(project.FwDataPath, MotifProductVersion.CurrentText, (database, _) =>
            CommandOutcome<string>.Success(new ProposalRepository(database).GetDraft(draftName).ProposalJson!)).Value!;
        using var draftDoc = JsonDocument.Parse(draftJson);
        var stagedSets = draftDoc.RootElement.GetProperty("operations").EnumerateArray()
            .Where(op => op.GetProperty("kind").GetString() == HumanJudgmentCustomFieldOperationKinds.Set)
            .ToArray();
        Assert.Equal(3, stagedSets.Length);
        foreach (var setOp in stagedSets)
        {
            var data = setOp.GetProperty("after").GetProperty("text").GetString()!;
            var recordId = setOp.GetProperty("target").GetString()!;
            var judgment = HumanJudgmentCodec.ParseData(data, projectGuid, recordId);
            Assert.Equal(JudgmentActorKind.Agent, judgment.Actor!.Kind);
            Assert.StartsWith(Actor.McpPrefix, judgment.Actor.Id, StringComparison.Ordinal);
        }
        AssertProjectUnchanged(project, projectHash, savedDispositions);

        // An agent over MCP cannot override, revise, or retract a person's Ruling.
        var personRuling = AddPersonDisposition(project.FwDataPath, projectGuid,
            findingId["P-adhoc-duplicate:".Length..], finding.GetProperty("evidenceDigest").GetString()!);
        var disposeRefused = await session.Client.CallToolAsync("motif_dispose_parsimony_finding",
            new Dictionary<string, object?>
            {
                ["project"] = project.FwDataPath,
                ["report_id"] = reportId,
                ["finding_id"] = findingId,
                ["disposition"] = "fix",
                ["record_type_id"] = recordTypeId,
                ["draft"] = draftName,
                ["reason"] = "Agent tries to override.",
            });
        Assert.True(disposeRefused.IsError == true);
        Assert.Equal(ParsimonyRefusalCodes.PersonRulingProtected,
            disposeRefused.StructuredContent!.Value.GetProperty("code").GetString());

        var reviseRefused = await session.Client.CallToolAsync("motif_revise_parsimony_disposition",
            new Dictionary<string, object?>
            {
                ["project"] = project.FwDataPath,
                ["draft"] = draftName,
                ["record_id"] = personRuling.RecordId,
                ["expected_heads"] = new[] { new
                {
                    revisionId = personRuling.Head.RevisionId,
                    contentDigest = personRuling.Head.ContentDigest,
                } },
                ["disposition"] = "fix",
                ["reason"] = "Agent tries to revise person Ruling.",
            });
        Assert.True(reviseRefused.IsError == true);
        Assert.Equal(ParsimonyRefusalCodes.PersonRulingProtected,
            reviseRefused.StructuredContent!.Value.GetProperty("code").GetString());

        var retractRefused = await session.Client.CallToolAsync("motif_retract_parsimony_disposition",
            new Dictionary<string, object?>
            {
                ["project"] = project.FwDataPath,
                ["draft"] = draftName,
                ["record_id"] = personRuling.RecordId,
                ["expected_heads"] = new[] { new
                {
                    revisionId = personRuling.Head.RevisionId,
                    contentDigest = personRuling.Head.ContentDigest,
                } },
            });
        Assert.True(retractRefused.IsError == true);
        Assert.Equal(ParsimonyRefusalCodes.PersonRulingProtected,
            retractRefused.StructuredContent!.Value.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PhonologyToolsUseDraftReferencesAndReturnActionableRefusals()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        var soundsStart = await session.CallAsync("motif_start_proposal", ("draft", "sounds"), ("label", "Add vowel context"),
            ("rationale", "Synthetic phonological contrast."));
        var phoneme = await session.CallAsync("motif_add_phoneme", ("draft", "sounds"), ("name", "z"), ("representations", new[] { "z" }));
        var phonemeId = phoneme.GetProperty("result").GetProperty("operations").EnumerateArray()
            .Single(o => o.GetProperty("kind").GetString()!.EndsWith("/createPhonemes")).GetProperty("entityId").GetString()!;
        var naturalClass = await session.CallAsync("motif_add_natural_class", ("draft", "sounds"),
            ("name", "new consonants"), ("abbreviation", "NewC"), ("members", new[] { phonemeId }));
        var classId = naturalClass.GetProperty("result").GetProperty("operations")[0].GetProperty("entityId").GetString()!;
        await session.CallAsync("motif_add_environment", ("draft", "sounds"), ("name", "after new consonant"),
            ("left", new[] { new { naturalClass = classId } }), ("right", new[] { new { boundary = "word" } }));
        var rule = await session.CallAsync("motif_add_phonological_rule", ("draft", "sounds"),
            ("name", "delete z between z"), ("direction", "simultaneous"),
            ("input", new[] { new { phoneme = phonemeId } }), ("output", Array.Empty<object>()),
            ("left", new[] { new { phoneme = phonemeId } }),
            ("right", new[] { new { phoneme = phonemeId } }));
        var ruleOperations = rule.GetProperty("result").GetProperty("operations").EnumerateArray().ToArray();
        Assert.Contains(ruleOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/phPhonData/createPhonRules");
        Assert.Contains(ruleOperations, operation =>
            operation.GetProperty("kind").GetString() == "grammar/phSegmentRule/setDisabled");
        var refused = await session.Client.CallToolAsync("motif_add_natural_class", new Dictionary<string, object?>
        {
            ["project"] = project.FwDataPath, ["draft"] = "sounds", ["name"] = "duplicate", ["abbreviation"] = "NewC", ["members"] = new[] { phonemeId },
        });
        Assert.True(refused.IsError);
        var text = ((TextContentBlock)refused.Content[0]).Text;
        Assert.Contains("already exists", text);
        Assert.Contains("Next:", text);
        await session.CallAsync("motif_proposal_black", ("proposal_id", soundsStart.GetProperty("result").GetProperty("proposalId").GetString()!), ("rung", 1), ("section", "test fixture"));
        await session.CallAsync("motif_finalize_proposal", ("draft", "sounds"));
    }

    [Fact]
    public async Task AffixProcessToolResolvesEarlierStagedReferencesAndPersistsTypedOperations()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        await session.CallAsync("motif_start_proposal", ("draft", "process"),
            ("label", "Add a copying affix"), ("rationale", "The process repeats the matched stem."));
        var phoneme = await session.CallAsync("motif_add_phoneme", ("draft", "process"),
            ("name", "process-qh"), ("representations", new[] { "qh" }));
        var phonemeId = phoneme.GetProperty("result").GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("kind").GetString()!.EndsWith("/createPhonemes", StringComparison.Ordinal))
            .GetProperty("entityId").GetString()!;
        var naturalClass = await session.CallAsync("motif_add_natural_class", ("draft", "process"),
            ("name", "process vowels"), ("abbreviation", "PV"), ("members", new[] { phonemeId }));
        var naturalClassId = naturalClass.GetProperty("result").GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("kind").GetString() == "grammar/phPhonData/createNaturalClasses")
            .GetProperty("entityId").GetString()!;

        var authored = await session.CallAsync("motif_add_affix_process", ("draft", "process"),
            ("morph_type", CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value),
            ("gloss", "repeat"), ("analysis_ws", "en"),
            ("msa", new { kind = "unclassified", category = CanonicalId.FromGuid(project.Seed.PartOfSpeechId).Value }),
            ("input", new object[]
            {
                new { name = "vowel", naturalClass = naturalClassId },
                new { name = "stem", remaining = true },
            }),
            ("output", new object[]
            {
                new { copy = "vowel" }, new { copy = "stem" },
                new { insert = new[] { phonemeId } }, new { copy = "stem" },
            }));

        Assert.True(authored.GetProperty("ok").GetBoolean(), authored.ToString());
        var reportedOperations = authored.GetProperty("result").GetProperty("operations").EnumerateArray().ToArray();
        Assert.Contains(reportedOperations, operation =>
            operation.GetProperty("kind").GetString() == "lexical/lexEntry/createLexemeForm");
        Assert.Equal(4, reportedOperations.Count(operation =>
            operation.GetProperty("kind").GetString() == "grammar/moAffixProcess/createOutput"));

        var entryId = reportedOperations.Single(operation =>
            operation.GetProperty("kind").GetString() == "lexical/lexDb/createEntries").GetProperty("entityId").GetString()!;
        var allomorph = await session.CallAsync("motif_add_affix_process_allomorph", ("draft", "process"),
            ("entry", entryId), ("input", new object[] { new { name = "stem", remaining = true } }),
            ("output", new object[] { new { insert = new[] { phonemeId } }, new { copy = "stem" } }));
        Assert.True(allomorph.GetProperty("ok").GetBoolean(), allomorph.ToString());

        using var database = ProjectMotifDatabase.Open(project.FwDataPath);
        var draft = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft("process").ProposalJson!);
        Assert.Contains(draft.ComposerProvenance, item =>
            item.GetProperty("composer").GetString() == "AuthorAffixProcess");
        Assert.Contains(draft.ComposerProvenance, item =>
            item.GetProperty("composer").GetString() == "AuthorAffixProcessAllomorph");
        Assert.Contains(draft.Operations, operation => operation.Kind == "lexical/lexEntry/createAlternateForms" &&
            operation.After["class"].GetString() == "MoAffixProcess");
        Assert.Contains(draft.Operations, operation => operation.Kind == "lexical/lexEntry/createLexemeForm" &&
            operation.After["class"].GetString() == "MoAffixProcess");
        Assert.Contains(draft.Operations, operation => operation.Kind == "grammar/moInsertPhones/addRefContent" &&
            operation.After.Values.Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == phonemeId));
        Assert.Contains(draft.Operations, operation => operation.Kind == "grammar/phSimpleContextNC/setFeatureStructure" &&
            operation.After.Values.Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == naturalClassId));
    }

    [Fact]
    public async Task EditingOnePhonemeRepresentationReportsOneOperation()
    {
        using var project = seeded.CopyProject(pristine);
        var phonemeId = seeded.PhonemeMId;

        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        await session.CallAsync("motif_start_proposal", ("draft", "respell"),
            ("label", "Respell a phoneme"), ("rationale", "Keep its identity."));
        var result = await session.CallAsync("motif_edit_phoneme", ("draft", "respell"), ("target", phonemeId),
            ("respell", new object[] { new { from = "m", to = "mh" } }));

        Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
        Assert.Equal(1, result.GetProperty("result").GetProperty("operationCount").GetInt32());
        Assert.StartsWith("Draft now has 1 operation.", result.GetProperty("next").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MergePhonemeToolStagesTheMergeAndNeverApplies()
    {
        using var project = seeded.CopyProject(pristine);
        var sourceGuid = seeded.PhonemeMGuid;
        var sourceId = seeded.PhonemeMId;
        var targetId = seeded.PhonemeNId;
        var phonemeCount = seeded.PhonemeCount;

        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        await session.CallAsync("motif_start_proposal", ("draft", "merge"),
            ("label", "Merge m into n"), ("rationale", "The language writes one nasal two ways."));
        var merged = await session.CallAsync("motif_merge_phoneme", ("draft", "merge"),
            ("source", sourceId), ("target", targetId));

        Assert.True(merged.GetProperty("ok").GetBoolean(), merged.ToString());
        using (var database = ProjectMotifDatabase.Open(project.FwDataPath))
        {
            var draft = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft("merge").ProposalJson!);
            Assert.Contains(draft.ComposerProvenance, item => item.GetProperty("composer").GetString() == "MergePhoneme");
            Assert.Contains(draft.Operations, operation => operation.Kind == "grammar/phPhonemeSet/deletePhonemes");
        }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => session.CallAsync("motif_merge_phoneme",
            ("draft", "merge"), ("source", targetId), ("target", targetId)));
        Assert.Contains("phoneme-merge-same", refused.Message, StringComparison.Ordinal);

        using var unchanged = new FwDataProjectLoader().LoadScratchCopy(project.FwDataPath);
        var phonemes = unchanged.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC;
        Assert.Equal(phonemeCount, phonemes.Count);
        Assert.Contains(phonemes, item => item.Guid == sourceGuid);
    }

    [Fact]
    public async Task ChangeAffixKindToolStagesTheNewInfoAndNeverApplies()
    {
        using var project = seeded.CopyProject(pristine);
        string msaId;
        Guid msaGuid = default;
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.FwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var form = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.Form.set_String(cache.DefaultVernWs, "mi");
                var category = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().First();
                var msa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = category;
                var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                msaGuid = msa.Guid;
            });
            msaId = CanonicalId.FromGuid(msaGuid).Value;
            new FwDataProjectLoader().Save(cache);
        }

        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        await session.CallAsync("motif_start_proposal", ("draft", "kind"),
            ("label", "Prefix is derivational"), ("rationale", "The prefix makes a new word."));
        var changed = await session.CallAsync("motif_change_affix_kind", ("draft", "kind"),
            ("msa", msaId), ("kind", "derivational"));

        Assert.True(changed.GetProperty("ok").GetBoolean(), changed.ToString());
        using (var database = ProjectMotifDatabase.Open(project.FwDataPath))
        {
            var draft = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft("kind").ProposalJson!);
            Assert.Contains(draft.ComposerProvenance, item => item.GetProperty("composer").GetString() == "ChangeAffixKind");
            Assert.Contains(draft.Operations, operation => operation.Kind == "lexical/lexEntry/deleteMorphoSyntaxAnalyses");
        }

        await Assert.ThrowsAnyAsync<Exception>(() => session.CallAsync("motif_change_affix_kind",
            ("draft", "kind"), ("msa", msaId), ("kind", "stem")));

        using var unchanged = new FwDataProjectLoader().LoadScratchCopy(project.FwDataPath);
        Assert.IsAssignableFrom<IMoInflAffMsa>(unchanged.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(msaGuid));
    }

    [Fact]
    public async Task EditPhonemeToolStagesADigraphOnAnEarlierPhonemeAndNeverApplies()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "phonology");
        await session.CallAsync("motif_start_proposal", ("draft", "digraphs"),
            ("label", "Add ng"), ("rationale", "The language writes the velar nasal as ng."));
        var phoneme = await session.CallAsync("motif_add_phoneme", ("draft", "digraphs"),
            ("name", "q"), ("representations", new[] { "q" }));
        Assert.True(phoneme.GetProperty("ok").GetBoolean(), phoneme.ToString());
        var phonemeId = phoneme.GetProperty("result").GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("kind").GetString()!.EndsWith("/createPhonemes", StringComparison.Ordinal))
            .GetProperty("entityId").GetString()!;

        var edited = await session.CallAsync("motif_edit_phoneme", ("draft", "digraphs"),
            ("target", phonemeId), ("add", new object[] { new { representation = "qh" } }));

        Assert.True(edited.GetProperty("ok").GetBoolean(), edited.ToString());
        using var database = ProjectMotifDatabase.Open(project.FwDataPath);
        var draft = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft("digraphs").ProposalJson!);
        Assert.Contains(draft.ComposerProvenance, item => item.GetProperty("composer").GetString() == "EditPhoneme");
        Assert.Contains(draft.Operations, operation => operation.Kind == "grammar/phCode/setRepresentation" &&
            operation.After["text"].GetString() == "qh");
    }

    [Fact]
    public async Task AllomorphConditionToolAcceptsItsCamelCaseIntentFields()
    {
        using var project = seeded.CopyProject(pristine);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "parsimony-experimental");
        await session.CallAsync("motif_start_proposal", ("draft", "condition"),
            ("label", "Restrict one allomorph"), ("rationale", "The environment identifies its use."));

        var result = await session.CallAsync("motif_edit_allomorph_condition", ("draft", "condition"),
            ("target", CanonicalId.FromGuid(project.Seed.FirstLexemeFormId).Value), ("field", "phoneEnv"),
            ("expected_environments", Array.Empty<string>()), ("environments", Array.Empty<string>()));

        Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
        Assert.Equal(0, result.GetProperty("result").GetProperty("operationCount").GetInt32());
    }

    [Fact]
    public async Task AllomorphOrderToolAcceptsItsCamelCaseIntentFields()
    {
        using var project = seeded.CopyProject(pristine);
        var expectedAlternates = AddAlternateForms(project, project.Seed, count: 2);
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, "parsimony-experimental");
        await session.CallAsync("motif_start_proposal", ("draft", "order"),
            ("label", "Order alternate forms"), ("rationale", "The first form is preferred."));

        var result = await session.CallAsync("motif_order_allomorphs", ("draft", "order"),
            ("target", CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value),
            ("expected_alternates", expectedAlternates), ("alternates", expectedAlternates.Reverse().ToArray()));

        Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
        Assert.True(result.GetProperty("result").GetProperty("operationCount").GetInt32() > 0);
    }

    private sealed class ScratchDirectoryCleanup(string path) : IDisposable
    {
        public void Dispose()
        {
            SeededWalkthroughFixture.TryQuiesceAllDatabases(path);
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task MotifProposalsListsAppliedProposalsByComposerLikeTheCliVerb()
    {
        using var project = seeded.CopyProject(pristine);
        const string version = "1.0";
        Assert.True(ProposalCommands.New(new NewDraftRequest(project.FwDataPath, version, "by-composer", "By composer"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeBatch(new ComposeBatchRequest(project.FwDataPath, version, "by-composer", """
            {"intents":[
              {"verb":"compose-author-phoneme","as":"ph","intent":{"name":"zz","representations":["ʒʒ"]}},
              {"verb":"compose-author-natural-class","intent":{"name":"back","abbreviation":"B","members":["@ph:phonemes"]}}
            ]}
            """), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(project.FwDataPath, "by-composer", "By composer", "Two verbs made these.");
        var id = DraftRationale.Finalize(new FinalizeRequest(project.FwDataPath, version, "by-composer")).Value!.ProposalId;
        Assert.True(DryRunJobRunner.Run(project.FwDataPath, version, id).Succeeded);
        var applied = ProposalCommands.Apply(new ApplyRequest(project.FwDataPath, version, id, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var verb = applied.Value!.Effects.First(effect => effect.Composer is not null).Composer!;
        Assert.Contains(applied.Value.Effects, effect => effect.Composer != verb && effect.Composer is not null);
        Assert.Equal(applied.Value.Effects.Count, applied.Value.EffectsSummary.ByComposer!.Values.Sum());
        await using var session = await seeded.BindSharedAsync(project.FwDataPath, null, openStore: false);

        var viaMcp = (await session.CallAsync("motif_proposals", ("applied", true), ("composer", verb))).GetProperty("result");
        var viaCli = SIL.Motif.Contract.Responses.ProjectionJson.ToNode(SIL.Motif.Commands.Catalog.ProposalStandingsCommand.Read(
            new SIL.Motif.Contract.Requests.ProposalStandingsRequest(project.FwDataPath, Applied: true, Composer: verb)).Value!)!;

        var card = Assert.Single(viaMcp.GetProperty("proposals").EnumerateArray());
        Assert.Equal(id, card.GetProperty("proposalId").GetString());
        Assert.Equal(viaCli["proposals"]![0]!["appliedComposers"]!.ToJsonString(),
            JsonNode.Parse(card.GetProperty("appliedComposers").GetRawText())!.ToJsonString());
        var none = (await session.CallAsync("motif_proposals", ("composer", "compose-author-environment"))).GetProperty("result");
        Assert.Equal(0, none.GetProperty("proposals").GetArrayLength());
    }

    internal sealed class Session : IAsyncDisposable
    {
        private readonly CancellationTokenSource? _stop;
        private readonly Task _server;
        private readonly bool _ownsServer;

        private Session(McpClient client, Task server, CancellationTokenSource? stop, string project, bool ownsServer)
        {
            _project = project;
            Client = client;
            _server = server;
            _stop = stop;
            _ownsServer = ownsServer;
        }

        private readonly string _project;

        public McpClient Client { get; }

        public string ProjectPath => _project;

        public static async Task<Session> StartServerAsync(McpLaunchOptions options)
        {
            options = options with { ParserPath = FakeParser.ExecutablePath };
            var toServer = new Pipe();
            var fromServer = new Pipe();
            var stop = new CancellationTokenSource();
            var server = Task.Run(() => MotifMcpServer.RunAsync(options, toServer.Reader.AsStream(),
                fromServer.Writer.AsStream(), TextWriter.Null, stop.Token));
            var connecting = McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()));
            if (await Task.WhenAny(connecting, server) == server) await server;
            var client = await connecting;
            return new Session(client, server, stop, string.Empty, ownsServer: true);
        }

        public static Session Bind(Session server, string project, bool openStore = true)
        {
            if (openStore) Assert.True(ProposalCommands.Open(new OpenRequest(project, "1.0")).Succeeded);
            KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), project,
                Path.GetFileNameWithoutExtension(project));
            return new Session(server.Client, Task.CompletedTask, stop: null, project, ownsServer: false);
        }

        public static async Task<Session> StartAsync(string project, McpLaunchOptions options, bool openStore = true)
        {
            if (openStore) Assert.True(ProposalCommands.Open(new OpenRequest(project, "1.0")).Succeeded);
            KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), project,
                Path.GetFileNameWithoutExtension(project));
            options = options with { ParserPath = FakeParser.ExecutablePath };

            var toServer = new Pipe();
            var fromServer = new Pipe();
            var stop = new CancellationTokenSource();
            var server = Task.Run(() => MotifMcpServer.RunAsync(options, toServer.Reader.AsStream(),
                fromServer.Writer.AsStream(), TextWriter.Null, stop.Token));
            var connecting = McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()));
            if (await Task.WhenAny(connecting, server) == server) await server;
            var client = await connecting;
            return new Session(client, server, stop, project, ownsServer: true);
        }

        public async Task<JsonElement> CallAsync(string tool, params (string Name, object? Value)[] arguments)
        {
            var input = arguments.ToDictionary(pair => pair.Name, pair => pair.Value);
            if (tool is not ("motif_guide" or "motif_list_projects")) input.TryAdd("project", _project);
            // An agent's staging call cites a Guide section; the seeded project has GDR-1.
            if (await TakesGuide(tool)) input.TryAdd("guide", "GDR-1");
            var result = await Client.CallToolAsync(tool, input);
            Assert.True(result.IsError != true, ((TextContentBlock)result.Content[0]).Text);
            return result.StructuredContent!.Value;
        }

        private HashSet<string>? _guideTools;

        private async Task<bool> TakesGuide(string tool)
        {
            _guideTools ??= (await Client.ListToolsAsync()).Where(item =>
                item.JsonSchema.TryGetProperty("properties", out var properties) && properties.TryGetProperty("guide", out _))
                .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
            return _guideTools.Contains(tool);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_ownsServer) return;
            await Client.DisposeAsync();
            _stop!.Cancel();
            try { await _server.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException) { }
        }
    }

    private static CanonicalId CreateAllomorphProhibition(CopiedWalkthroughProject project)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project.FwDataPath, cacheLease);
        var prohibition = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.Disabled = false;
        });
        var id = CanonicalId.FromGuid(prohibition.Guid);
        new FwDataProjectLoader().Save(cache);
        return id;
    }

    private static (string AlternateId, string Ws, string ExpectedForm) AddAlternateFormWithInfo(
        CopiedWalkthroughProject project, SeededProject seed)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = loader.LoadCacheForWrite(project.FwDataPath, cacheLease);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
        var formFactory = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>();
        string alternateId = "";
        string expectedForm = "";
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var form = formFactory.Create();
            entry.AlternateFormsOS.Add(form);
            form.MorphTypeRA = entry.LexemeFormOA!.MorphTypeRA;
            form.Form.set_String(cache.DefaultVernWs, "motifa1");
            alternateId = CanonicalId.FromGuid(form.Guid).Value;
            expectedForm = form.Form.get_String(cache.DefaultVernWs).Text;
        });
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        loader.Save(cache);
        return (alternateId, ws, expectedForm);
    }

    private static string[] AddAlternateForms(CopiedWalkthroughProject project, SeededProject seed, int count)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = loader.LoadCacheForWrite(project.FwDataPath, cacheLease);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
        var formFactory = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>();
        var ids = new List<string>(count);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            for (var index = 0; index < count; index++)
            {
                var form = formFactory.Create();
                entry.AlternateFormsOS.Add(form);
                form.MorphTypeRA = entry.LexemeFormOA!.MorphTypeRA;
                form.Form.set_String(cache.DefaultVernWs, $"motifa{index + 1}");
                ids.Add(CanonicalId.FromGuid(form.Guid).Value);
            }
        });
        loader.Save(cache);
        return ids.ToArray();
    }

    // A Trial needs a registered corpus, which the walkthrough project does not have.
    private static void RegisterCorpus(string fwDataPath)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(fwDataPath)!;
        using var cache = loader.LoadCacheForWrite(fwDataPath, lease);
        SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, fwDataPath, SeededProject.FirstForm);
        loader.Save(cache);
    }

    private static SavedDispositionPair SeedSavedDispositions(CopiedWalkthroughProject project)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project.FwDataPath, cacheLease);
        var fieldId = NotebookJudgmentFixture.InitializeReservedField(cache);
        var notebook = cache.LangProject.ResearchNotebookOA;
        var recordTypes = notebook.RecTypesOA;
        ICmPossibility recordType = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            recordTypes ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            notebook.RecTypesOA = recordTypes;
            recordType = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            recordTypes.PossibilitiesOS.Add(recordType);
            recordType.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Motif disposition", cache.DefaultAnalWs));
        });
        var projectId = CanonicalId.FromGuid(cache.LangProject.Guid).Value;
        var values = new[]
        {
            CreateSavedDisposition(projectId, ParsimonyDispositionKind.Keep, "Existing choice to revise."),
            CreateSavedDisposition(projectId, ParsimonyDispositionKind.Fix, "Existing choice to retract."),
        };
        foreach (var judgment in values)
        {
            var record = NotebookJudgmentFixture.AddRecord(cache,
                CanonicalId.Parse(judgment.RevisionId).ToGuid(), fieldId, HumanJudgmentCodec.Format(judgment));
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => record.TypeRA = recordType);
        }
        new FwDataProjectLoader().Save(cache);
        return new SavedDispositionPair(ToSavedHead(values[0]), ToSavedHead(values[1]));
    }

    private static HumanJudgment CreateSavedDisposition(string projectId, ParsimonyDispositionKind disposition,
        string reason)
    {
        var revisionId = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        return new HumanJudgment(projectId, revisionId, revisionId, [],
            new DispositionJudgment(new ProjectJudgmentSubject(projectId), "P-adhoc-duplicate", disposition,
                "sha256:" + new string('a', 64), "p-adhoc-duplicate/v1", "the FieldWorks project", "Duplicate rules"),
            Reason: reason, Actor: new JudgmentActor(JudgmentActorKind.Agent));
    }

    private static SavedDisposition ToSavedHead(HumanJudgment judgment) => new(judgment.RevisionId,
        new JudgmentPredecessor(judgment.RevisionId, HumanJudgmentCodec.LogicalDigest(judgment)));

    private static SavedDisposition AddPersonDisposition(string fwDataPath, string projectId,
        string prohibitionGuid, string evidenceDigest)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(fwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(fwDataPath, cacheLease);
        var fieldId = HumanJudgmentFieldSchema.ResolveRequiredFieldId(cache, HumanJudgmentFieldSchema.DataFieldName);
        var recordType = cache.LangProject.ResearchNotebookOA.RecTypesOA.PossibilitiesOS.Cast<ICmPossibility>().First();
        var digest = evidenceDigest.StartsWith("sha256:", StringComparison.Ordinal) ? evidenceDigest : "sha256:" + evidenceDigest;
        var revisionId = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var judgment = new HumanJudgment(projectId, revisionId, revisionId, [],
            new DispositionJudgment(
                new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib",
                    CanonicalId.FromGuid(Guid.Parse(prohibitionGuid)).Value)),
                "P-adhoc-duplicate", ParsimonyDispositionKind.Keep, digest,
                MeasureCatalog.Find("P-adhoc-duplicate")!.QueryId!, "prohibition", "Duplicate rules"),
            Reason: "Person keeps this rule.", Actor: new JudgmentActor(JudgmentActorKind.Human, "cli:linguist"));
        var record = NotebookJudgmentFixture.AddRecord(cache,
            CanonicalId.Parse(judgment.RevisionId).ToGuid(), fieldId, HumanJudgmentCodec.Format(judgment));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => record.TypeRA = recordType);
        new FwDataProjectLoader().Save(cache);
        return ToSavedHead(judgment);
    }

    private static CanonicalId[] CreateDuplicateAllomorphProhibitions(CopiedWalkthroughProject project)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project.FwDataPath, cacheLease);
        var prohibitions = new IMoAlloAdhocProhib[2];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            for (var index = 0; index < prohibitions.Length; index++)
            {
                prohibitions[index] = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
                cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibitions[index]);
            }
        });
        new FwDataProjectLoader().Save(cache);
        return prohibitions.Select(item => CanonicalId.FromGuid(item.Guid)).ToArray();
    }

    private static object Prohibition(string id, string primary, string other) => new
    {
        prohibitionGuid = id,
        kind = "allomorph",
        disabled = false,
        adjacency = "somewhereToLeft",
        primaryGuid = primary,
        targetKind = "allomorph",
        others = new[] { new { targetGuid = other, targetKind = "allomorph" } },
        loaded = true,
    };

    private static JsonElement[] AssertDraftComposers(string projectPath, string draftName, string proposalId,
        string[] expectedComposers)
    {
        var review = ProposalReview.Read(new ProposalReviewRequest(projectPath, proposalId), TestActors.Person);
        Assert.True(review.Succeeded, review.Refusal?.Message);
        Assert.True(review.Value!.IsDraft);
        Assert.Equal(draftName, review.Value.DraftName);
        Assert.Equal(expectedComposers.Length, review.Value.Entries.Count);

        var draft = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var record = new ProposalRepository(database).GetDraft(draftName);
            return CommandOutcome<string>.Success(record.ProposalJson!);
        });
        Assert.True(draft.Succeeded, draft.Refusal?.Message);
        using var json = JsonDocument.Parse(draft.Value!);
        var composers = json.RootElement.GetProperty("composerProvenance").EnumerateArray().ToArray();
        Assert.Equal(expectedComposers, composers.Select(item => item.GetProperty("composer").GetString()));
        return composers.Select(item => item.GetProperty("input").Clone()).ToArray();
    }

    private static void AssertProjectUnchanged(CopiedWalkthroughProject project, string expectedHash,
        SavedDispositionPair savedDispositions)
    {
        Assert.Equal(expectedHash, HashProject(project.FwDataPath));
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project.FwDataPath);
        var snapshot = HumanJudgmentReader.Read(cache);
        Assert.Equal(2, snapshot.Judgments.Count);
        Assert.Empty(snapshot.Unavailable);
        Assert.Contains(snapshot.Judgments, item => item.RecordId == savedDispositions.ToRevise.RecordId &&
            item.Judgment.Body is DispositionJudgment { Disposition: ParsimonyDispositionKind.Keep });
        Assert.Contains(snapshot.Judgments, item => item.RecordId == savedDispositions.ToRetract.RecordId &&
            item.Judgment.Body is DispositionJudgment { Disposition: ParsimonyDispositionKind.Fix });
    }

    private static string HashProject(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static bool SamePath(string left, string right) => string.Equals(Path.GetFullPath(left),
        Path.GetFullPath(right), HostPaths.Comparison);

    private static Dictionary<string, byte[]> CaptureStoreFiles(string store)
    {
        var directory = Path.GetDirectoryName(store)!;
        return Directory.GetFiles(directory, Path.GetFileName(store) + "*")
            .Where(file => !file.EndsWith("-wal", StringComparison.Ordinal) &&
                !file.EndsWith("-shm", StringComparison.Ordinal))
            .ToDictionary(file => file, File.ReadAllBytes, StringComparer.Ordinal);
    }

    private static void AssertStoreFilesUnchanged(string store, IReadOnlyDictionary<string, byte[]> expected)
    {
        var actual = CaptureStoreFiles(store);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal).Select(Path.GetFileName),
            actual.Keys.Order(StringComparer.Ordinal).Select(Path.GetFileName));
        foreach (var (file, bytes) in expected) Assert.Equal(bytes, actual[file]);
    }

    private static DraftState ReadDraftState(string projectPath, string draftName)
    {
        var result = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var json = new ProposalRepository(database).GetDraft(draftName).ProposalJson!;
            return CommandOutcome<DraftState>.Success(new(json, Encoding.UTF8.GetBytes(json), DraftRevision.Compute(json)));
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }

    private static void AssertDraftStateUnchanged(DraftState before, DraftState after)
    {
        Assert.Equal(before.ProposalJson, after.ProposalJson);
        Assert.True(before.ProposalJsonBytes.AsSpan().SequenceEqual(after.ProposalJsonBytes));
        Assert.Equal(before.Revision, after.Revision);
    }

    private static string AddDuplicateAffixRetirementIntent(CopiedWalkthroughProject project, SeededProject seed)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project.FwDataPath, cacheLease);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
        var prefix = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
            .GetObject(MoMorphTypeTags.kguidMorphPrefix);
        IMoAffixAllomorph[] forms = new IMoAffixAllomorph[2];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            for (var index = 0; index < forms.Length; index++)
            {
                forms[index] = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(forms[index]);
                forms[index].MorphTypeRA = prefix;
                forms[index].Form.set_String(cache.DefaultVernWs, "t1-retirement-duplicate");
            }
        });
        new FwDataProjectLoader().Save(cache);

        var entryId = CanonicalId.FromGuid(entry.Guid);
        var identities = forms.Select(form => new AllomorphIdentity(
            CanonicalId.FromGuid(form.Guid).Value,
            entryId.Value,
            form.ClassName,
            "alternate",
            "prefix",
            AllomorphRetirementSemanticDigest.Compute(cache, form),
            null)).ToArray();
        return RetireAllomorphCodec.ToJson(new RetireAllomorphIntentDocument(
            new RetireAllomorphIntent(entryId.Value, AllomorphRetirementScope.Affix,
                [identities[0]], [], [], []),
            [identities[1]]));
    }

    private sealed record SavedDisposition(string RecordId, JudgmentPredecessor Head);

    private sealed record DraftState(string ProposalJson, byte[] ProposalJsonBytes, string Revision);

    private sealed record SavedDispositionPair(SavedDisposition ToRevise, SavedDisposition ToRetract);

    private static CanonicalId CreateAffixSlot(CopiedWalkthroughProject project)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project.FwDataPath, cacheLease);
        var category = (IPartOfSpeech)cache.ServiceLocator.GetInstance<ICmObjectRepository>()
            .GetObject(project.Seed.PartOfSpeechId);
        IMoInflAffixSlot slot = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            category.AffixSlotsOC.Add(slot);
            slot.Name.set_String(cache.DefaultAnalWs, "MCP slot");
        });
        var id = CanonicalId.FromGuid(slot.Guid);
        new FwDataProjectLoader().Save(cache);
        return id;
    }
}
