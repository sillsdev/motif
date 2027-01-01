using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class AssessRoundTripArgvTests : IClassFixture<AssessRoundTripArgvTests.SharedFixture>, IDisposable
{
    public sealed class SharedFixture : IDisposable
    {
        private static readonly string[] ParserSidecars =
        [
            "_fake-pangloss.json",
            "_pangloss-invocations.log",
            "_pangloss-serve-trace-requests.log",
            "_pangloss-stored-analyses.log",
            "_pangloss-argv.json",
            "_pangloss-environment.json",
        ];

        private readonly PristineProjectFixture _pristine;
        private readonly string _root;
        private readonly string _parserDir;
        private readonly string _parserPath;
        private readonly string _workDir;
        private readonly string _workerRoot;
        private readonly string _baselineSnapshotDir;
        private readonly string _baselineWorkerSnapshotDir;
        private string? _baselineFwDataName;
        private bool _baselineBuilt;

        public SharedFixture(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            _root = MachineScope.UniqueScratch("motif-cli-assess-roundtrip-fixture-");
            try
            {
                Directory.CreateDirectory(_root);
                _parserDir = Path.Combine(_root, "parser");
                _parserPath = FakeParser.Copy(_parserDir);
                _workDir = Path.Combine(_root, "work");
                _workerRoot = Path.Combine(_root, "worker");
                _baselineSnapshotDir = Path.Combine(_root, "baseline-snapshot");
                _baselineWorkerSnapshotDir = Path.Combine(_root, "baseline-worker-snapshot");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string PrepareFakeParser(object behavior)
        {
            foreach (var name in ParserSidecars)
            {
                var path = Path.Combine(_parserDir, name);
                if (File.Exists(path)) File.Delete(path);
            }
            FakeParser.BehaveBesideExecutable(_parserPath, behavior);
            return _parserPath;
        }

        internal (string Project, string WorkerRoot) RestoreBaselineProject()
        {
            if (!_baselineBuilt)
            {
                BuildBaselineSnapshot();
                _baselineBuilt = true;
            }
            RestoreDirectory(_baselineSnapshotDir, _workDir);
            RestoreDirectory(_baselineWorkerSnapshotDir, _workerRoot);
            return (Path.Combine(_workDir, _baselineFwDataName!), _workerRoot);
        }

        private void BuildBaselineSnapshot()
        {
            ResetTargetDirectory(_workDir);
            ResetTargetDirectory(_workerRoot);
            var copiedPath = _pristine.CopyProjectFile();
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            try
            {
                PristineProjectFixture.CopyFieldWorksProjectFiles(copiedDir, _workDir);
            }
            finally
            {
                TryDeleteDirectory(copiedDir);
            }
            _baselineFwDataName = Path.GetFileName(copiedPath);
            var workProject = Path.Combine(_workDir, _baselineFwDataName);
            Directory.CreateDirectory(_workerRoot);
            var result = CliInProcess.Run(_workerRoot, null, false,
                "baseline", "capture", "--project", workProject, "--json");
            Assert.True(result.ExitCode == 0, result.FailureDetails);
            SnapshotDirectoryAtomic(_workDir, _baselineSnapshotDir);
            SnapshotDirectoryAtomic(_workerRoot, _baselineWorkerSnapshotDir);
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
            ResetTargetDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                ResetTargetDirectory(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string targetDir)
        {
            ResetTargetDirectory(targetDir);
            CopyDirectory(snapshotDir, targetDir);
        }

        private static void ResetTargetDirectory(string targetDir)
        {
            var stores = CollectMotifStores(targetDir);
            QuiesceAllDatabases(targetDir);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static HashSet<string> CollectMotifStores(string root)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(root)) return stores;
            foreach (var fwData in Directory.EnumerateFiles(root, "*.fwdata", SearchOption.AllDirectories))
                stores.Add(StorePathFor(fwData));
            foreach (var db in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
                stores.Add(db);
            foreach (var db in Directory.EnumerateFiles(root, "motif.db", SearchOption.AllDirectories))
                stores.Add(db);
            return stores;
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var db in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(db);
                if (File.Exists(db)) MotifDatabase.CheckpointHeldExclusively(db);
                StoreFiles.Quiesce(db);
            }
            foreach (var db in Directory.EnumerateFiles(root, "motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(db);
                if (File.Exists(db)) CheckpointMachineDb(db);
                StoreFiles.Quiesce(db);
            }
        }

        private static void CheckpointMachineDb(string path)
        {
            var fullPath = MachineScope.FullPath(path);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 30,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = command.ExecuteReader();
            if (reader.Read() && (reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0))
                throw new IOException("The machine store's write-ahead log could not be fully checkpointed.");
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
                    continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
            }
        }

        internal static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var db in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(db); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
            if (_root is not null)
            {
                QuiesceAllDatabases(_root);
                TryDeleteDirectory(_root);
            }
        }
    }

    private readonly string _root = MachineScope.UniqueScratch("motif-assess-roundtrip-");
    private readonly string _workerRoot;
    private readonly PristineProjectFixture _pristine;
    private readonly SharedFixture _shared;

    public AssessRoundTripArgvTests(PristineProjectFixture pristine, SharedFixture shared)
    {
        _pristine = pristine;
        _shared = shared;
        _workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(_workerRoot);
    }

    [Fact]
    public async Task AssessJsonPreservesReadingIdentityAcrossAChangeInFeatureValue()
    {
        var project = _pristine.CopyProjectFile();
        var seed = _pristine.Seed;
        var loader = new FwDataProjectLoader();
        Guid msaId = default, otherMsaId = default, otherSenseId = default;
        Guid featureId = default, oldValueId = default, newValueId = default, specId = default;
        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = loader.LoadCacheForWrite(project, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var entry = services.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
                var sense = entry.SensesOS[0];
                var msa = (IMoStemMsa)sense.MorphoSyntaxAnalysisRA;
                msaId = msa.Guid;
                var otherSense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(otherSense);
                otherSense.MorphoSyntaxAnalysisRA = msa;
                otherSense.Gloss.set_String(cache.DefaultAnalWs, SeededProject.FirstGloss);
                otherSenseId = otherSense.Guid;
                var wordform = services.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString(SeededProject.FirstForm, cache.DefaultVernWs));
                foreach (var selected in new[] { sense, otherSense })
                {
                    var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
                    analysis.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = entry.LexemeFormOA;
                    bundle.MsaRA = msa;
                    bundle.SenseRA = selected;
                }
                otherMsaId = services.GetInstance<ILexSenseRepository>().GetObject(seed.SecondSenseId)
                    .MorphoSyntaxAnalysisRA.Guid;

                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
                var oldValue = services.GetInstance<IFsSymFeatValFactory>().Create();
                var newValue = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(oldValue);
                feature.ValuesOC.Add(newValue);
                msa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                msa.MsFeaturesOA.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = feature;
                spec.ValueRA = oldValue;
                (featureId, oldValueId, newValueId, specId) = (feature.Guid, oldValue.Guid, newValue.Guid, spec.Guid);
            });
            loader.Save(cache);
        }

        var first = new { form = seed.FirstLexemeFormId, msa = msaId, inflType = (string?)null, guessedString = (string?)null };
        var second = first with { form = seed.SecondLexemeFormId, msa = otherMsaId };
        var parser = CopyFakeParser(new
        {
            words = new[]
            {
                new { word = SeededProject.FirstForm, outcome = "complete", analyses = new[]
                {
                    new { morphs = new[] { first, second } },
                    new { morphs = new[] { first, second } },
                    new { morphs = new[] { second, first } },
                    new { morphs = new[] { first with { form = Guid.NewGuid() } } },
                } },
            },
        });
        var words = Path.Combine(_root, "identity-words.txt");
        File.WriteAllText(words, SeededProject.FirstForm + "\n");

        async Task<ReadingSignature?[]> Assess()
        {
            await CaptureBaseline(project);
            var result = await CliInProcess.RunAsync(_workerRoot, parser, false, "assess", project, "--words", words, "--json");
            Assert.True(result.ExitCode == 0, result.FailureDetails);
            using var json = JsonDocument.Parse(result.Output);
            var word = json.RootElement.GetProperty("words")[0];
            var readings = word.GetProperty("readings").EnumerateArray()
                .Select((reading, index) => (Index: reading.TryGetProperty("sourceIndex", out var source)
                    ? source.GetInt32() : index, Signature: reading.GetProperty("signature").Deserialize<ReadingSignature>()))
                .OrderBy(reading => reading.Index).ToArray();
            // The second row repeats the first, so it is read once and the places count the distinct readings.
            Assert.Equal([0, 1, 2], readings.Select(reading => reading.Index));
            var stored = word.GetProperty("storedAnalyses").EnumerateArray().ToArray();
            Assert.Equal(2, stored.Length);
            Assert.Equal(stored[0].GetProperty("morphs")[0].GetProperty("gloss").GetString(),
                stored[1].GetProperty("morphs")[0].GetProperty("gloss").GetString());
            var native = stored.Select(reading => reading.GetProperty("signature").Deserialize<ReadingSignature>()!).ToArray();
            Assert.NotEqual(native[0], native[1]);
            Assert.Equal(new[] { Id(seed.FirstSenseId), Id(otherSenseId) }.Order(StringComparer.Ordinal),
                native.Select(reading => reading.SenseId).Order(StringComparer.Ordinal));
            return readings.Select(reading => reading.Signature).ToArray();
        }

        var before = await Assess();
        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = loader.LoadCacheForWrite(project, cacheLease))
        {
            var objects = cache.ServiceLocator.ObjectRepository;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                ((IFsClosedValue)objects.GetObject(specId)).ValueRA = (IFsSymFeatVal)objects.GetObject(newValueId));
            loader.Save(cache);
        }
        var after = await Assess();

        Assert.Equal(3, before.Length);
        Assert.Equal(3, after.Length);
        Assert.Null(before[2]);
        Assert.Null(after[2]);
        Assert.NotEqual(before[0], before[1]);
        Assert.NotEqual(before[0], after[0]);
        var morph = Assert.IsType<ReadingSignature>(before[0]).Morphemes[0];
        Assert.Equal(Id(seed.FirstEntryId), morph.EntryId);
        Assert.Equal(Id(seed.FirstLexemeFormId), morph.AllomorphId);
        Assert.Equal(Id(msaId), morph.MsaId);
        Assert.Equal(ReadingSenseStatus.Ambiguous, morph.SenseStatus);
        Assert.Null(morph.SenseId);
        Assert.Equal(new[] { Id(seed.FirstSenseId), Id(otherSenseId) }.Order(StringComparer.Ordinal), morph.SenseCandidates);
        Assert.Equal(Id(seed.SecondSenseId), before[0]!.Morphemes[1].SenseId);
        Assert.Empty(before[0]!.Morphemes[1].FeatureValues);
        var featureValue = Assert.Single(morph.FeatureValues);
        Assert.Equal(ReadingFeatureRole.Stem, featureValue.Role);
        Assert.Equal(Id(featureId), Assert.Single(featureValue.FeaturePath));
        Assert.Equal(Id(oldValueId), Assert.Single(featureValue.ValueIds));
        Assert.Equal(Id(newValueId), Assert.Single(Assert.Single(after[0]!.Morphemes[0].FeatureValues).ValueIds));

        static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
    }

    [Fact]
    public async Task AssessReportsAKilledParserAsARefusalAndStoresNothing()
    {
        var words = Path.Combine(_root, "killed-words.txt");
        File.WriteAllText(words, "motifa\n");

        foreach (var (mode, standardError, expectedCode) in new[]
        {
            ("fail", "", "assess.parser-killed"),
            ("success", "", "assess.parser-killed"),
            ("fail", "memory allocation of 4096 bytes failed", "assess.out-of-memory"),
        })
        {
            var (project, workerRoot) = _shared.RestoreBaselineProject();
            var scenario = $"{mode} '{standardError}': ";
            var memory = expectedCode == "assess.out-of-memory";
            var exitCode = memory ? 1 : HostPlatform.IsWindows ? -1 : 137;
            var parser = CopyFakeParser(new
            {
                mode = !memory && mode == "fail" ? "killed" : mode,
                killOnExit = !memory && mode == "success", exitCode = memory ? 1 : 0, standardError,
            });
            var start = CliProcess.CreateStartInfo(workerRoot, parser, false,
                "assess", project, "--words", words, "--json");
            start.Environment[MotifSettings.MachineScope] = Guid.NewGuid().ToString("N");
            var result = await CliInProcess.RunAsync(start);

            Assert.True(result.ExitCode == 2, scenario + result.Error + result.Output);
            Assert.True(string.IsNullOrWhiteSpace(result.Output), scenario + result.Output);
            FailureEnvelope failure;
            try
            {
                failure = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
            }
            catch (System.Text.Json.JsonException exception)
            {
                throw new Xunit.Sdk.XunitException(
                    $"{scenario}Standard error was not a failure envelope ({exception.Message}). It was: [{result.Error}]");
            }
            Assert.True(expectedCode == failure.Code, scenario + result.Error);
            Assert.Equal(FailureReason.Refused, failure.Reason);
            Assert.Equal(exitCode.ToString(CultureInfo.InvariantCulture), failure.Detail!["exitCode"]);
            Assert.True(ReadAssessmentCount(project) == 0L, scenario + "an Assessment was stored");
        }
    }

    [Fact]
    public async Task AParseMovedOutOfTheSmallLaneSaysSoInTheJsonEnvelopeAlone()
    {
        var words = Path.Combine(_root, "moved-words.txt");
        File.WriteAllText(words, "motifa\n");
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var parser = CopyFakeParser(new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" });
        var start = CliProcess.CreateStartInfo(workerRoot, parser, false,
            "assess", project, "--words", words, "--json");
        start.Environment[MotifSettings.MachineScope] = Guid.NewGuid().ToString("N");

        var result = await CliInProcess.RunAsync(start);

        Assert.True(result.ExitCode == 2, result.Error + result.Output);
        var envelope = ReadOneEnvelope(result.Error);
        Assert.Contains(envelope.GetProperty("notices").EnumerateArray(), notice =>
            notice.GetProperty("text").GetString()!.Contains("goes on in the whole-corpus lane"));
    }

    private static System.Text.Json.JsonElement ReadOneEnvelope(string standardError)
    {
        try { return System.Text.Json.JsonDocument.Parse(standardError).RootElement.Clone(); }
        catch (System.Text.Json.JsonException exception)
        {
            throw new Xunit.Sdk.XunitException($"Standard error was not one envelope ({exception.Message}): [{standardError}]");
        }
    }

    [Fact]
    public async Task AJsonCommandWithAnUnresolvableProjectPathStillAnswersWithOneEnvelope()
    {
        var tooLong = Path.Combine(_root, new string('p', 6000), "x.fwdata");
        var start = CliProcess.CreateStartInfo(_workerRoot, null, false, "assess", tooLong, "--json");
        var result = await CliInProcess.RunAsync(start);

        Assert.NotEqual(0, result.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(result.Output), result.Output);
        System.Text.Json.JsonDocument envelope;
        try { envelope = System.Text.Json.JsonDocument.Parse(result.Error); }
        catch (System.Text.Json.JsonException exception)
        {
            throw new Xunit.Sdk.XunitException($"Standard error was not one envelope ({exception.Message}): [{result.Error}]");
        }
        Assert.False(envelope.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task ACorpusInAnotherWritingSystemShowsItsWarningInEveryAssessAndWritingSystemsOutput()
    {
        var project = _pristine.CopyProjectFile();
        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease))
        {
            var seededText = SeededProject.SeedText(cache, _pristine.Seed);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                services.WritingSystemManager.GetOrSet("ta", out var tamil);
                var systems = services.WritingSystems;
                systems.VernacularWritingSystems.Add(tamil);
                systems.CurrentVernacularWritingSystems.Add(tamil);
                var text = services.GetInstance<ITextRepository>().GetObject(seededText.TextId);
                var paragraph = text.ContentsOA.ParagraphsOS[0] as IStTxtPara;
                var segment = services.GetInstance<ISegmentFactory>().Create();
                paragraph!.SegmentsOS.Add(segment);
                segment.AnalysesRS.Add(services.GetInstance<IWfiWordformFactory>().Create(
                    TsStringUtils.MakeString("scriptonly", tamil.Handle)));
            });
            new FwDataProjectLoader().Save(cache);
        }
        await CaptureBaseline(project);
        var parser = CopyFakeParser(new { words = new[] { new { word = "motifa", outcome = "complete" } } });
        var words = Path.Combine(_root, "warning-words.txt");
        File.WriteAllText(words, "motifa\n");

        var human = await CliInProcess.RunAsync(_workerRoot, parser, false, "assess", project, "--words", words);
        var summary = await CliInProcess.RunAsync(_workerRoot, parser, false, "assess", project, "--words", words, "--summary");
        var json = await CliInProcess.RunAsync(_workerRoot, parser, false, "assess", project, "--words", words, "--json");
        var systemsText = await CliInProcess.RunAsync(_workerRoot, null, false, "writing-systems", "--project", project);

        foreach (var run in new[] { human, summary, json, systemsText })
        {
            Assert.True(run.ExitCode == 0, run.FailureDetails);
            Assert.Contains("forms transduce", run.Output);
        }
        Assert.Contains("1 in ta", json.Output);
    }

    [Fact]
    public async Task AssessAsJsonStoresARunThatOverviewReads()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var setup = CliInProcess.Run(workerRoot, null, false, "selection", "set-default", "--project", project,
            "--name", "Default", "--add-words", "motifa", "--json");
        Assert.True(setup.ExitCode == 0, setup.FailureDetails);

        var parser = CopyFakeParser(new { words = new[] { new { word = "motifa", outcome = "complete" } } });
        var assessed = await CliInProcess.RunAsync(workerRoot, parser, false, "assess", project, "--json");

        Assert.True(assessed.ExitCode == 0, assessed.FailureDetails);
        var response = ProjectionJson.Deserialize<AssessCommandResponse>(assessed.Output)!;
        Assert.Contains("motifa", response.Selection.Words);
        Assert.NotEmpty(response.AssessmentIds);

        var overviewResult = await CliInProcess.RunAsync(workerRoot, null, false,
            "overview", "--project", project, "--json");
        Assert.True(overviewResult.ExitCode == 0, overviewResult.FailureDetails);
        var overview = ProjectionJson.Deserialize<OverviewResponse>(overviewResult.Output)!;
        Assert.Contains(overview.AssessmentId, response.AssessmentIds);
    }

    [Fact]
    public async Task AStoredAssessmentIsPagedAndWrittenWithoutParsingAgain()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var wordsPath = Path.Combine(_root, "stored-words.txt");
        File.WriteAllLines(wordsPath, ["motifa", "motifb", "motifc"]);
        var parser = CopyFakeParser(new
        {
            words = new[]
            {
                new { word = "motifa", outcome = "complete" },
                new { word = "motifb", outcome = "complete" },
                new { word = "motifc", outcome = "complete" },
            },
        });
        var first = await CliInProcess.RunAsync(workerRoot, parser, false,
            "assess", project, "--words", wordsPath, "--summary", "--limit", "1", "--json");
        Assert.True(first.ExitCode == 0, first.FailureDetails);
        using var firstPage = JsonDocument.Parse(first.Output);
        var id = firstPage.RootElement.GetProperty("assessment").GetString()!;
        var cursor = firstPage.RootElement.GetProperty("nextCursor").GetString()!;
        var stored = StoredAssessments(project);

        // No parser is configured from here on, so a parse could not succeed.
        var second = await CliInProcess.RunAsync(workerRoot, null, false,
            "assess", project, "--assessment", id, "--cursor", cursor, "--limit", "1", "--json");
        Assert.True(second.ExitCode == 0, second.FailureDetails);
        using var secondPage = JsonDocument.Parse(second.Output);
        Assert.Equal("motifb", secondPage.RootElement.GetProperty("words")[0].GetProperty("word").GetString());

        var unlimited = await CliInProcess.RunAsync(workerRoot, null, false, "assess", project, "--assessment", id);
        Assert.True(unlimited.ExitCode == 0, unlimited.FailureDetails);
        Assert.Contains("motifc", unlimited.Output, StringComparison.Ordinal);

        var outPath = Path.Combine(_root, "all-words.json");
        var written = await CliInProcess.RunAsync(workerRoot, null, false,
            "assess", project, "--assessment", id, "--out", outPath, "--json");
        Assert.True(written.ExitCode == 0, written.FailureDetails);
        using var receipt = JsonDocument.Parse(written.Output);
        Assert.Equal(3, receipt.RootElement.GetProperty("out").GetProperty("rows").GetInt32());
        using var file = JsonDocument.Parse(File.ReadAllText(outPath));
        var rows = file.RootElement.GetProperty("words").EnumerateArray().ToArray();
        Assert.Equal(new[] { "motifa", "motifb", "motifc" }, rows.Select(row => row.GetProperty("word").GetString()!));
        Assert.True(JsonElement.DeepEquals(secondPage.RootElement.GetProperty("words")[0], rows[1]));

        var bare = await CliInProcess.RunAsync(workerRoot, parser, false,
            "assess", project, "--words", wordsPath, "--summary", "--cursor", cursor);
        Assert.NotEqual(0, bare.ExitCode);
        Assert.Contains("--assessment", bare.FailureDetails, StringComparison.Ordinal);
        var malformed = await CliInProcess.RunAsync(workerRoot, parser, false,
            "assess", project, "--words", wordsPath, "--cursor", "x");
        Assert.NotEqual(0, malformed.ExitCode);
        Assert.Contains("--assessment", malformed.FailureDetails, StringComparison.Ordinal);

        var unpaired = await CliInProcess.RunAsync(workerRoot, null, false,
            "assess", project, "--assessment", id, "--force");
        Assert.NotEqual(0, unpaired.ExitCode);
        Assert.Contains("--out", unpaired.FailureDetails, StringComparison.Ordinal);

        var again = await CliInProcess.RunAsync(workerRoot, null, false,
            "assess", project, "--assessment", id, "--out", outPath, "--json");
        Assert.NotEqual(0, again.ExitCode);
        Assert.Contains("read.out-exists", again.FailureDetails, StringComparison.Ordinal);
        var unwritable = await CliInProcess.RunAsync(workerRoot, null, false,
            "assess", project, "--assessment", id, "--out", Path.Combine(outPath, "under-a-file.json"), "--json");
        Assert.NotEqual(0, unwritable.ExitCode);
        Assert.Contains("read.out-unwritable", unwritable.FailureDetails, StringComparison.Ordinal);
        Assert.Equal(stored, StoredAssessments(project));
    }

    private static long StoredAssessments(string project)
    {
        var database = Directory.EnumerateFiles(Path.GetDirectoryName(project)!, "*.motif.db").Single();
        using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Assessments;";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task AssessWithAWordsFileMeasuresOnlyThoseWords()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var selection = CliInProcess.Run(workerRoot, null, false, "selection", "set-default",
            "--project", project, "--name", "Default", "--add-words", "motifanalysed", "--json");
        Assert.True(selection.ExitCode == 0, selection.FailureDetails);
        var wordsPath = Path.Combine(_root, "words.txt");
        File.WriteAllLines(wordsPath, ["motifa", "motifb"]);
        var parser = CopyFakeParser(new
        {
            words = new[]
            {
                new { word = "motifa", outcome = "complete" },
                new { word = "motifb", outcome = "complete" },
            },
        });

        var assessed = await CliInProcess.RunAsync(workerRoot, parser, false,
            "assess", project, "--words", wordsPath, "--json");

        Assert.True(assessed.ExitCode == 0, assessed.FailureDetails);
        var response = ProjectionJson.Deserialize<AssessCommandResponse>(assessed.Output)!;
        Assert.Equal(new[] { "motifa", "motifb" }, response.Selection.Words);
        Assert.Equal(new[] { "motifa", "motifb" }, response.Words.Select(row => row.Word));
        Assert.DoesNotContain("motifanalysed", response.Words.Select(row => row.Word));
    }

    [Fact]
    public async Task AssessReplacesUpdatesOnlyTheExplicitlyNamedRunsWords()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var setup = CliInProcess.Run(workerRoot, null, false, "selection", "set-default", "--project", project,
            "--name", "Default", "--add-words", "motifa,motifb", "--json");
        Assert.True(setup.ExitCode == 0, setup.FailureDetails);
        var parser = CopyFakeParser(new
        {
            words = new[]
            {
                new { word = "motifa", outcome = "complete" },
                new { word = "motifb", outcome = "complete" },
            },
        });
        var first = await CliInProcess.RunAsync(workerRoot, parser, false, "assess", project, "--json");
        Assert.True(first.ExitCode == 0, first.FailureDetails);
        var firstResponse = ProjectionJson.Deserialize<AssessCommandResponse>(first.Output)!;
        var baseId = firstResponse.Words.First().Origin!.AssessmentId;
        var wordsPath = Path.Combine(_root, "reparse.txt");
        File.WriteAllLines(wordsPath, ["motifa"]);

        var replacement = await CliInProcess.RunAsync(workerRoot, parser, false,
            "assess", project, "--words", wordsPath, "--replaces", baseId, "--json");

        Assert.True(replacement.ExitCode == 0, replacement.FailureDetails);
        var replacementResponse = ProjectionJson.Deserialize<AssessCommandResponse>(replacement.Output)!;
        var replacementId = Assert.Single(replacementResponse.Words).Origin!.AssessmentId;
        Assert.NotEqual(baseId, replacementId);
    }

    [Fact]
    public async Task WholeRunLimitExitsFiveAndDoesNotStorePartialResults()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var wordsPath = Path.Combine(_root, "budget-words.txt");
        File.WriteAllText(wordsPath, "motifa" + Environment.NewLine);
        var heartbeat = Path.Combine(_root, "budget-heartbeat.txt");
        var parserIdPath = Path.Combine(_root, "budget-parser-id.txt");
        var parser = CopyFakeParser(new { heartbeatPath = heartbeat, processIdPath = parserIdPath });
        using var lane = new SteppedLane(DateTimeOffset.UtcNow);
        using var installed = TimingLanes.Use(lane);
        AssessCommand.BudgetDurationForTests.Value = TimeSpan.FromSeconds(8);
        Task<CliProcessResult>? pending = null;
        try
        {
            pending = Task.Run(() => CliInProcess.Run(workerRoot, parser, false,
                "assess", project, "--words", wordsPath, "--max-seconds", "60", "--json"));
            var ready = await Wait.ForAsync(() => (File.Exists(heartbeat) && TryReadProcessId(parserIdPath) is not null) || pending.IsCompleted,
                TimeSpan.FromSeconds(30));
            if (pending.IsCompleted)
                Assert.Fail($"The CLI exited before the fake parser started.{Environment.NewLine}{(await pending).FailureDetails}");
            Assert.True(ready, "Timed out waiting for the fake parser to start its held batch.");
            lane.Advance(TimeSpan.FromSeconds(8));
            var result = await Wait.Bound(pending,
                "the budget-limited assess CLI run to finish", TimeSpan.FromMinutes(30));
            Assert.True(result.ExitCode == 5, result.FailureDetails);
            var failure = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
            Assert.Equal("assessment.stopped-by-budget", failure.Code);
            Assert.Equal(FailureReason.StoppedByBudget, failure.Reason);
            Assert.Equal("0", failure.Detail!["wordsDone"]);
            Assert.Equal("1", failure.Detail["wordsNotDone"]);
            Assert.True(File.Exists(heartbeat), result.FailureDetails);
            Assert.NotNull(TryReadProcessId(parserIdPath));
            await AssertProcessStopped(TryReadProcessId(parserIdPath)!.Value);
            Assert.Equal(0L, ReadAssessmentCount(project));
            Assert.Equal(0L, ReadInvocationCount(project));
        }
        finally
        {
            if (pending is { IsCompleted: false })
            {
                lane.Advance(TimeSpan.FromSeconds(8));
                try { await Wait.Bound(pending, "the budget-limited assess CLI run to stop", TimeSpan.FromMinutes(1)); }
                catch { }
            }
            AssessCommand.BudgetDurationForTests.Value = null;
        }
    }

    [Fact]
    public async Task InterruptingAssessStopsTheParserAndStoresNothing()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var wordsPath = Path.Combine(_root, "words.txt");
        File.WriteAllText(wordsPath, "motifa" + Environment.NewLine);
        var heartbeat = Path.Combine(_root, "parser-heartbeat.txt");
        var parserIdPath = Path.Combine(_root, "parser-process-id.txt");
        var parser = CopyFakeParser(new { heartbeatPath = heartbeat, processIdPath = parserIdPath });
        var start = CliProcess.CreateStartInfo(workerRoot, parser, false,
            "assess", project, "--words", wordsPath, "--json");
        using var launched = InterruptibleCli.Start(start);

        int? parserId = null;
        await Wait.ForAsync(() =>
        {
            if (File.Exists(heartbeat) && TryReadProcessId(parserIdPath) is { } parsedId) parserId = parsedId;
            return parserId is not null || launched.HasExited;
        }, TimeSpan.FromSeconds(30));
        if (parserId is null)
        {
            if (!launched.HasExited) launched.Stop();
            await Wait.Bound(launched.WaitForExitAsync(), "the stopped CLI to exit after parser startup failed", TimeSpan.FromMinutes(1));
            Assert.Fail($"The fake parser did not start its held batch.{Environment.NewLine}" +
                launched.ReadStderr() + launched.ReadStdout());
        }
        Assert.False(launched.HasExited, "The CLI exited before cancellation was sent.");

        Assert.True(launched.Interrupt(), "Could not send Ctrl+Break to the CLI process group.");
        await Wait.Bound(launched.WaitForExitAsync(), "the interrupted CLI to exit", TimeSpan.FromMinutes(30));
        var error = launched.ReadStderr();
        var output = launched.ReadStdout();
        Assert.True(launched.ExitCode == 2, $"Expected cancelled exit code 2.{Environment.NewLine}{error}");
        var failure = ProjectionJson.Deserialize<FailureEnvelope>(error)!;
        Assert.Equal("assessment.cancelled", failure.Code);
        Assert.Equal(FailureReason.Cancelled, failure.Reason);
        Assert.Empty(output);
        await AssertProcessStopped(parserId.Value);
        Assert.Equal(0L, ReadAssessmentCount(project));
        Assert.Equal(0L, ReadInvocationCount(project));
        var statsCacheRoot = Path.Combine(workerRoot, "assessment-runs");
        if (Directory.Exists(statsCacheRoot))
        {
            Assert.Empty(Directory.EnumerateDirectories(statsCacheRoot));
            Assert.All(Directory.EnumerateFiles(statsCacheRoot), path => Assert.EndsWith(".owner", path, StringComparison.Ordinal));
        }
    }

    public void Dispose()
    {
        SharedFixture.QuiesceAllDatabases(_root);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private Task CaptureBaseline(string project)
    {
        var result = CliInProcess.Run(_workerRoot, null, false,
            "baseline", "capture", "--project", project, "--json");
        Assert.True(result.ExitCode == 0, result.FailureDetails);
        return Task.CompletedTask;
    }

    private string CopyFakeParser(object behavior) => _shared.PrepareFakeParser(behavior);

    private static long ReadAssessmentCount(string projectPath) => ReadCount(projectPath, "Assessments");

    private static long ReadInvocationCount(string projectPath) => ReadCount(projectPath, "AssessmentInvocations");

    private static long ReadCount(string projectPath, string table)
    {
        var project = new ProjectLocator(Path.GetFullPath(projectPath), Path.GetFileNameWithoutExtension(projectPath));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (long)command.ExecuteScalar()!;
    }

    private static async Task AssertProcessStopped(int processId)
    {
        try
        {
            using var parser = Process.GetProcessById(processId);
            await Wait.Bound(parser.WaitForExitAsync(), "the fake parser process to exit", TimeSpan.FromMinutes(30));
            Assert.True(parser.HasExited);
        }
        catch (ArgumentException) { }
    }

    private static int? TryReadProcessId(string path)
    {
        try
        {
            return int.TryParse(File.ReadAllText(path), NumberStyles.None, CultureInfo.InvariantCulture,
                out var processId) ? processId : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
