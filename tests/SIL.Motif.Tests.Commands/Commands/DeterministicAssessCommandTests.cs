using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins <see cref="AssessCommand"/> over a real, file-backed seeded project, against a fake
/// <see cref="IAssessor"/> and a <see cref="FakeInvoker"/>: a first run capturing a Baseline and
/// recording Assessments, a second run reusing that Baseline, cancellation recording nothing, an empty
/// Selection's refusal, and the reported progress stages.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class DeterministicAssessCommandTests : IClassFixture<DeterministicAssessCommandTests.SeededTemplate>, IDisposable
{
    private static readonly SelectionRequest AllWordforms = new(true, [], [], false, null);

    private readonly PristineProjectFixture _pristine;
    private readonly SeededTemplate _template;
    private readonly string _managedRootsParent =
        MachineScope.Scratch("SIL.Motif.AssessCommandTests", Guid.NewGuid().ToString("N"));

    public sealed class SeededTemplate : IDisposable
    {
        private readonly string _root =
            MachineScope.Scratch("SIL.Motif.AssessCommandTemplate", Guid.NewGuid().ToString("N"));
        private readonly Dictionary<string, string> _sharedParsers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AssessedSnapshot> _snapshots = new(StringComparer.Ordinal);

        public string SourceDir { get; }
        public string OneExtraEntrySourceDir { get; }
        public string TwoExtraEntriesSourceDir { get; }
        public string FwDataFileName { get; }
        public SeededText Seeded { get; }

        public SeededTemplate(PristineProjectFixture pristine)
        {
            Directory.CreateDirectory(_root);
            using (var cache = pristine.NewScratch())
            {
                Seeded = SeededProject.SeedText(cache, pristine.Seed);
                new FwDataProjectLoader().SavePrivate(cache);
                SourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                FwDataFileName = Path.GetFileName(cache.ProjectId.Path);
            }

            OneExtraEntrySourceDir = Path.Combine(_root, "extra-1");
            PristineProjectFixture.CopyFieldWorksProjectFiles(SourceDir, OneExtraEntrySourceDir);
            using (var oneExtra = new FwDataProjectLoader().LoadScratchCopy(Path.Combine(OneExtraEntrySourceDir, FwDataFileName)))
            {
                NonUndoableUnitOfWorkHelper.Do(oneExtra.ActionHandlerAccessor,
                    () => oneExtra.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
                new FwDataProjectLoader().SavePrivate(oneExtra);
            }

            TwoExtraEntriesSourceDir = Path.Combine(_root, "extra-2");
            PristineProjectFixture.CopyFieldWorksProjectFiles(OneExtraEntrySourceDir, TwoExtraEntriesSourceDir);
            using (var twoExtra = new FwDataProjectLoader().LoadScratchCopy(Path.Combine(TwoExtraEntriesSourceDir, FwDataFileName)))
            {
                NonUndoableUnitOfWorkHelper.Do(twoExtra.ActionHandlerAccessor,
                    () => twoExtra.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
                new FwDataProjectLoader().SavePrivate(twoExtra);
            }
        }

        public string SharedParser(string key, object behaviour, string? grammarDigest = null,
            string? grammarDigestJson = null, bool differentBytes = false)
        {
            var fullKey = differentBytes ? key + "-other-bytes" : key;
            if (_sharedParsers.TryGetValue(fullKey, out var existing)) return existing;
            var dir = Path.Combine(_root, "parsers", fullKey);
            var parser = FakeParser.Copy(dir);
            FakeParser.BehaveBesideExecutable(parser, behaviour);
            if (grammarDigest is not null)
                File.WriteAllText(Path.Combine(dir, "_fake-pangloss-grammar-digest"), grammarDigest);
            if (grammarDigestJson is not null)
                File.WriteAllText(Path.Combine(dir, "_fake-pangloss-grammar-digest-json"), grammarDigestJson);
            if (differentBytes)
                File.AppendAllText(parser, " ");
            _sharedParsers[fullKey] = parser;
            return parser;
        }

        public (string FwDataPath, string ManagedRoot, AssessCommandResponse First) RestoreSnapshot(
            string key, string parser, TrialLimits limits, string[] words, bool reuseBefore = true,
            bool saveExtraEntryAfter = false)
        {
            if (!_snapshots.TryGetValue(key, out var snapshot))
            {
                var snapRoot = Path.Combine(_root, "snaps", key);
                var projDir = Path.Combine(snapRoot, "proj");
                var managedRoot = Path.Combine(snapRoot, "managed");
                var backupDir = Path.Combine(snapRoot, "backup");
                var fwDataPath = Path.Combine(projDir, FwDataFileName);
                var dbPath = ProjectDatabaseCatalog.DatabasePathFor(
                    new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath)));
                static void CleanSnapshotDirectory(string root, string databasePath)
                {
                    if (File.Exists(databasePath) || File.Exists(databasePath + "-wal") || File.Exists(databasePath + "-shm"))
                    {
                        StoreFiles.Quiesce(databasePath);
                        StoreFiles.DeleteWithSidecars(databasePath);
                    }
                    if (Directory.Exists(root))
                        Directory.Delete(root, recursive: true);
                }

                // Keep the final path so recorded absolute managedRoot paths stay valid.
                CleanSnapshotDirectory(snapRoot, dbPath);
                try
                {
                    Directory.CreateDirectory(managedRoot);
                    Directory.CreateDirectory(backupDir);
                    PristineProjectFixture.CopyFieldWorksProjectFiles(SourceDir, projDir);
                    var request = new AssessRequest(fwDataPath, new SelectionRequest(false, [], words, false, null));
                    var firstOutcome = AssessCommand.AssessWithLimits(request, managedRoot, parser, null,
                        CancellationToken.None, limits, reuseBefore: reuseBefore);
                    Assert.True(firstOutcome.Succeeded, firstOutcome.Refusal?.Message);
                    var first = firstOutcome.Value!;
                    if (saveExtraEntryAfter)
                        ReplaceProjectWithExtraEntry(fwDataPath, OneExtraEntrySourceDir, FwDataFileName);
                    StoreFiles.Quiesce(dbPath);
                    MotifDatabase.CheckpointHeldExclusively(dbPath);
                    File.Copy(fwDataPath, Path.Combine(backupDir, FwDataFileName), overwrite: true);
                    File.SetLastWriteTimeUtc(Path.Combine(backupDir, FwDataFileName), File.GetLastWriteTimeUtc(fwDataPath));
                    File.Copy(dbPath, Path.Combine(backupDir, Path.GetFileName(dbPath)), overwrite: true);
                    // Later tests on the same snapshot may trigger retention cleanup of the baseline's evidence files.
                    var backupManaged = Path.Combine(backupDir, "managed");
                    CopyDirectory(managedRoot, backupManaged);
                    snapshot = new AssessedSnapshot(fwDataPath, managedRoot, dbPath, backupDir, backupManaged, first);
                    _snapshots[key] = snapshot;
                }
                catch
                {
                    CleanSnapshotDirectory(snapRoot, dbPath);
                    throw;
                }
            }
            StoreFiles.Quiesce(snapshot.DbPath);
            StoreFiles.DeleteOrphanSidecars(snapshot.DbPath);
            var toml = Path.ChangeExtension(snapshot.FwDataPath, ".motif.toml");
            if (File.Exists(toml)) File.Delete(toml);
            var backupFw = Path.Combine(snapshot.BackupDir, FwDataFileName);
            File.Copy(backupFw, snapshot.FwDataPath, overwrite: true);
            File.SetLastWriteTimeUtc(snapshot.FwDataPath, File.GetLastWriteTimeUtc(backupFw));
            var backupDb = Path.Combine(snapshot.BackupDir, Path.GetFileName(snapshot.DbPath));
            File.Copy(backupDb, snapshot.DbPath, overwrite: true);
            if (Directory.Exists(snapshot.ManagedRoot))
                Directory.Delete(snapshot.ManagedRoot, recursive: true);
            CopyDirectory(snapshot.BackupManagedDir, snapshot.ManagedRoot);
            return (snapshot.FwDataPath, snapshot.ManagedRoot, snapshot.FirstResponse);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                File.Copy(file, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            }
        }

        public void Dispose()
        {
            foreach (var snapshot in _snapshots.Values)
                StoreFiles.Quiesce(snapshot.DbPath);
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed record AssessedSnapshot(
        string FwDataPath,
        string ManagedRoot,
        string DbPath,
        string BackupDir,
        string BackupManagedDir,
        AssessCommandResponse FirstResponse);

    private static void ReplaceProjectWithExtraEntry(string fwDataPath, string sourceDir, string fwDataFileName,
        DateTime? targetLastWriteUtc = null)
    {
        var previousWrite = File.GetLastWriteTimeUtc(fwDataPath);
        File.Copy(Path.Combine(sourceDir, fwDataFileName), fwDataPath, overwrite: true);
        var nextWrite = targetLastWriteUtc ?? previousWrite.AddMinutes(5);
        File.SetLastWriteTimeUtc(fwDataPath, nextWrite);
    }

    private void SaveAnotherEntry(SeededScratch seeded, int extraEntries = 1)
    {
        var sourceDir = extraEntries >= 2 ? _template.TwoExtraEntriesSourceDir : _template.OneExtraEntrySourceDir;
        ReplaceProjectWithExtraEntry(seeded.FwDataPath, sourceDir, _template.FwDataFileName);
    }

    private string SharedBalayCompleteParser(bool differentBytes = false) =>
        _template.SharedParser("balay-complete",
            new { words = new[] { new { word = "balay", outcome = "complete" } } },
            differentBytes: differentBytes);

    private SeededScratch RestoreBalaySnapshot(string key, string parser, TrialLimits limits,
        out string root, out AssessCommandResponse first, bool reuseBefore = true, bool saveExtraEntryAfter = false)
    {
        var (fwDataPath, managedRoot, response) = _template.RestoreSnapshot(
            key, parser, limits, ["balay"], reuseBefore, saveExtraEntryAfter);
        root = managedRoot;
        first = response;
        return new SeededScratch(fwDataPath, _template.Seeded);
    }

    public DeterministicAssessCommandTests(PristineProjectFixture pristine, SeededTemplate template)
    {
        _pristine = pristine;
        _template = template;
        Directory.CreateDirectory(_managedRootsParent);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRootsParent, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ARepeatedBeforeAssessmentReusesVerifiedEvidence()
    {
        var parser = SharedBalayCompleteParser();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        using var seeded = RestoreBalaySnapshot("balay-1s", parser, limits, out var root, out var first);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits,
            reuseBefore: true);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        var sourceFolder = Assert.Single(Directory.GetDirectories(Path.Combine(root, "assessment-sources")));
        Assert.True(File.Exists(Path.Combine(sourceFolder, "source.fwdata")));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(sourceFolder, "WritingSystemStore"), "*.ldml"));
        var parseId = first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;
        Assert.Equal([parseId], second.Value!.AssessmentIds);
        using var database = OpenDatabase(seeded.FwDataPath);
        var repository = new AssessmentRepository(database);
        Assert.Equal(SIL.Motif.Host.PanGloss.GrammarExportFormats.FwData,
            repository.Get(parseId).Invocation!.GrammarExportFormat);
        var parseWordsJson = JsonSerializer.Serialize(repository.Get(parseId).Words!.Select(word => word.Correctness));
        var report = SIL.Motif.Commands.ReportCommands.Produce(new SIL.Motif.Commands.Requests.ProduceReportRequest(
            seeded.FwDataPath, "1.0", parseId, "coverage", null, null), TestActors.Person);
        Assert.True(report.Succeeded, report.Refusal?.Message);
        Assert.Equal(SIL.Motif.Host.PanGloss.GrammarExportFormats.FwData, report.Value!.GrammarExportFormat);
        var fresh = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits);
        Assert.True(fresh.Succeeded, fresh.Refusal?.Message);
        var freshId = fresh.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;
        Assert.Equal(parseWordsJson,
            JsonSerializer.Serialize(repository.Get(freshId).Words!.Select(word => word.Correctness)));
    }

    [Fact]
    public void AGrownWordListFromDeclaredWordsReusesTheSelectionAndParsesOnlyTheDeclaredWord()
    {
        using var seeded = NewSeededScratch();
        var parser = _template.SharedParser("balay-ea-complete",
            new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "e\u0301a", outcome = "complete" } } });
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var grown = SIL.Motif.Commands.TrialDeclaredWords.Merge(["balay"],
            SIL.Motif.Commands.TrialDeclaredWords.Of(["\u00e9a"], null).Select(word => word.Normalize(System.Text.NormalizationForm.FormD))).ToArray();
        Assert.Equal(["balay", "e\u0301a"], grown);
        var second = AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], grown, false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(second.Succeeded, second.Refusal?.Code + ": " + second.Refusal?.Message);
        Assert.Equal(new ParseReuseReport(1, 1, null), second.Value!.ParseReuse);
    }

    [Fact]
    public void TheBeforeReuseKeyCoversWordsLimitsAndParser()
    {
        using var seeded = NewSeededScratch();
        var parser = _template.SharedParser("partial-ba-balay",
            new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "ba", outcome = "complete" } } });
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        string ParseId(AssessRequest asked, string path, TrialLimits asking) => Assert.IsType<AssessCommandResponse>(
            AssessCommand.AssessWithLimits(asked, root, path, null, CancellationToken.None, asking, reuseBefore: true).Value)
            .AssessmentIds.Where(id => OpenRepository(seeded.FwDataPath).Get(id).Kind == AssessmentKind.Coverage.ToStoredKind()).Single();

        var first = ParseId(request, parser, limits);
        Assert.Equal(first, ParseId(request, parser, limits));
        var otherWords = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay", "ba"], false, null));
        var longerResult = AssessCommand.AssessWithLimits(otherWords, root, parser, null,
            CancellationToken.None, limits, reuseBefore: true);
        Assert.True(longerResult.Succeeded, longerResult.Refusal?.Code + ": " + longerResult.Refusal?.Message);
        Assert.Equal(new ParseReuseReport(1, 1, null), longerResult.Value!.ParseReuse);

        var other = _template.SharedParser("partial-ba-balay",
            new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "ba", outcome = "complete" } } },
            differentBytes: true);
        using var database = OpenDatabase(seeded.FwDataPath);
        var assessments = new AssessmentRepository(database);
        var token = CurrentBaselineToken(seeded.FwDataPath);
        var firstRecord = assessments.Get(first);
        var selection = firstRecord.Selection;
        var baseScope = ScopeCodec.ReadTrial(firstRecord.ScopeJson, "test");
        var baseCollect = baseScope.Collect.Count == 0 ? [AssessmentKind.Coverage] : baseScope.Collect;
        AssessmentScope.Words Scope(TimeSpan? timeLimit, ParserWorkLimit workLimit) =>
            new(baseScope.Words, baseCollect, timeLimit, workLimit);

        Assert.Equal(first, BeforeAssessmentReuse.Find(database, assessments, token, selection, Scope(limits.PerWordLimit, limits.PerWordParserWorkLimit), seeded.Cache, parser, CancellationToken.None).AssessmentId);
        Assert.Null(BeforeAssessmentReuse.Find(database, assessments, token, selection,
            Scope(TimeSpan.FromMilliseconds(500), limits.PerWordParserWorkLimit), seeded.Cache, parser, CancellationToken.None).AssessmentId);
        Assert.Null(BeforeAssessmentReuse.Find(database, assessments, token, selection,
            Scope(limits.PerWordLimit, ParserWorkLimit.Unbounded), seeded.Cache, parser, CancellationToken.None).AssessmentId);
        Assert.Null(BeforeAssessmentReuse.Find(database, assessments, token, selection, Scope(limits.PerWordLimit, limits.PerWordParserWorkLimit), seeded.Cache, other, CancellationToken.None).AssessmentId);
    }

    [Fact]
    public void AReuseKeepsALongerEarlierSafetyNetAndSaysWhereItCameFrom()
    {
        var parser = SharedBalayCompleteParser();
        var earlier = new TrialLimits(TimeSpan.FromHours(5), ParserWorkLimit.Default);
        using var seeded = RestoreBalaySnapshot("balay-5h", parser, earlier, out _, out _);

        var adopted = SIL.Motif.Commands.JobCommands.FreezeTrialLimitsForReuse(
            new SIL.Motif.Commands.Requests.EnqueueTrialRequest(seeded.FwDataPath, "1.0", "x") { Limits = null }, parser);

        Assert.True(adopted.Succeeded, adopted.Refusal?.Message);
        Assert.Equal(TimeSpan.FromHours(5), adopted.Value!.Limits?.PerWordLimit);
        Assert.Contains("kept from assessment", adopted.Value.AdoptedNetDetail);
    }

    [Fact]
    public void AShorterEarlierSafetyNetNeverPinsTheLimit()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-3s", parser,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), out _, out _);
        var current = new TrialLimits(TimeSpan.FromSeconds(20), ParserWorkLimit.Default);

        var result = AdoptNet(seeded, current, parser);
        Assert.Equal(current, result.Limits);
        Assert.Null(result.Detail);
        var equal = AdoptNet(seeded, current with { PerWordLimit = TimeSpan.FromSeconds(3) }, parser);
        Assert.NotNull(equal.Detail);
    }

    [Fact]
    public void TheEarlierSafetyNetIsSkippedUnlessTheMeasurementIsTheSame()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-5h", parser,
            new TrialLimits(TimeSpan.FromHours(5), ParserWorkLimit.Default), out _, out _);
        var asking = new TrialLimits(TimeSpan.FromSeconds(2), ParserWorkLimit.Default);
        var token = CurrentBaselineToken(seeded.FwDataPath);
        var changedBaseline = new SIL.Motif.Contract.Baselines.BaselineToken(token.ProjectIdentity,
            "sha256:" + new string('a', 64), token.ProjectionVersion, token.CapturedUtc, token.BundleDigest);

        using (var database = OpenDatabase(seeded.FwDataPath))
        {
            var noTimeNet = asking with { PerWordLimit = null };
            var otherWorkLimit = asking with { PerWordParserWorkLimit = new ParserWorkLimit(100) };
            foreach (var (expectedLimits, result) in new[]
            {
                (asking, SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, token, asking, null)),
                (noTimeNet, SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, token, noTimeNet, parser)),
                (otherWorkLimit, SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, token, otherWorkLimit, parser)),
                (asking, SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, changedBaseline, asking, parser)),
            })
            {
                Assert.Equal(expectedLimits, result.Limits);
                Assert.Null(result.Detail);
            }

            var otherParser = SharedBalayCompleteParser(differentBytes: true);
            var byBytes = SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, token, asking, otherParser);
            Assert.Equal(asking, byBytes.Limits);
            Assert.Null(byBytes.Detail);

            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE Assessments SET Assessor = 'someone-else'";
                command.ExecuteNonQuery();
            }
            var byAssessor = SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, token, asking, parser);
            Assert.Equal(asking, byAssessor.Limits);
            Assert.Null(byAssessor.Detail);
        }
    }

    [Theory]
    [InlineData("timed-out")]
    [InlineData("capped")]
    public void IncompleteBeforeWordsAreNeverReused(string outcome)
    {
        using var seeded = NewSeededScratch();
        var parser = _template.SharedParser("balay-" + outcome,
            new { words = new[] { new { word = "balay", outcome } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var id = first.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
    }

    [Fact]
    public void AnApplyBoundBeforeAssessmentBeatsANewerHeaderWithAnotherLimit()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "bound-wins");
        var bound = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(5), ParserWorkLimit.Default), reuseBefore: false);
        var boundId = bound.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;
        using (var database = OpenDatabase(seeded.FwDataPath))
            new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database)
                .Bind(boundId, CurrentBaselineToken(seeded.FwDataPath).SemanticIdentity);
        var newer = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(2), ParserWorkLimit.Default), reuseBefore: false);
        Assert.NotEqual(boundId, newer.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId);

        var adopted = AdoptNet(seeded, new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), parser);
        Assert.Equal(TimeSpan.FromSeconds(5), adopted.Limits.PerWordLimit);
        Assert.Contains("Apply-bound", adopted.Detail);

        var reused = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            adopted.Limits, reuseBefore: true);
        Assert.True(reused.Value!.ReusedEvidence);
        Assert.Contains(boundId, reused.Value.AssessmentIds);
        Assert.Equal(new ParseReuseReport(1, 0, null), reused.Value.ParseReuse);
    }

    [Fact]
    public void WordsThatCompletedUnderASmallerLimitAreReusedUnderALargerOne()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-1s", parser,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), out var root, out var first);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var id = first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: true);

        Assert.Equal([id], second.Value!.AssessmentIds);
        Assert.Equal(new ParseReuseReport(1, 0, null), second.Value.ParseReuse);
        Assert.Equal("1 words reused, 0 parsed", second.Value.ParseReuse!.Describe());
    }

    [Fact]
    public void WordsThatCompletedUnderALargerLimitAreNotReusedUnderASmallerOne()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-3s", parser,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), out var root, out var first);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var id = first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);

        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
        Assert.Equal(0, second.Value.ParseReuse!.ReusedWords);
        Assert.Equal(1, second.Value.ParseReuse.ParsedWords);
        Assert.Contains("per-word time limit", second.Value.ParseReuse.Refusal);
    }

    [Fact]
    public void ATimedOutWordUnderASmallerLimitIsParsedAgainUnderALargerOne()
    {
        using var seeded = NewSeededScratch();
        var parser = _template.SharedParser("balay-timed-out",
            new { words = new[] { new { word = "balay", outcome = "timed-out" } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        var id = first.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: true);

        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
        Assert.Equal(1, second.Value.ParseReuse!.ParsedWords);
        Assert.Contains("timed out", second.Value.ParseReuse.Refusal);
    }

    [Fact]
    public void TheWorkComparisonSurvivesASmallerLimitReuse()
    {
        using var seeded = NewSeededScratch();
        var parser = _template.SharedParser("balay-work-100",
            new { words = new[] { new { word = "balay", outcome = "complete", parserWork = 100L } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var before = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        SIL.Motif.Worker.Store.AssessmentRecord beforeRecord;
        using (var beforeDatabase = OpenDatabase(seeded.FwDataPath))
            beforeRecord = new SIL.Motif.Worker.Store.AssessmentRepository(beforeDatabase)
                .GetSelected(before.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId);
        var after = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: false);
        using var selectedDatabase = OpenDatabase(seeded.FwDataPath);
        var repository = new SIL.Motif.Worker.Store.AssessmentRepository(selectedDatabase);
        var afterRecord = repository.GetSelected(after.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId);

        Assert.True(SIL.Motif.Commands.TrialWorkComparison.AreCompatible(beforeRecord, afterRecord, sameBaseline: true));
        Assert.False(SIL.Motif.Commands.TrialWorkComparison.AreCompatible(afterRecord, beforeRecord, sameBaseline: true));
        Assert.NotNull(SIL.Motif.Commands.TrialWorkComparison.Compare(beforeRecord, afterRecord, sameBaseline: true).BaselineWork);
    }

    [Fact]
    public void TheWorkComparisonStaysAtEqualLimitsWhenTheBaselineHasAWorkCappedWord()
    {
        using var seeded = NewSeededScratch();
        var parser = _template.SharedParser("balay-capped-work-100",
            new { words = new[] { new { word = "balay", outcome = "capped", parserWork = 100L } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var before = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: false);
        SIL.Motif.Worker.Store.AssessmentRecord beforeRecord;
        using (var beforeDatabase = OpenDatabase(seeded.FwDataPath))
            beforeRecord = new SIL.Motif.Worker.Store.AssessmentRepository(beforeDatabase)
                .GetSelected(before.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId);
        var after = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: false);
        using var database = OpenDatabase(seeded.FwDataPath);
        var repository = new SIL.Motif.Worker.Store.AssessmentRepository(database);
        var afterRecord = repository.GetSelected(after.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId);

        Assert.True(SIL.Motif.Commands.TrialWorkComparison.AreCompatible(beforeRecord, afterRecord, sameBaseline: true));
        Assert.True(beforeRecord.Words!.Single().IsIncomplete);
    }

    [Fact]
    public void ABoundBeforeRecordMatchesTheLaterBaselineOnlyThroughItsBinding()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-1s", parser,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), out var root, out var first);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        SIL.Motif.Worker.Store.AssessmentRecord record;
        using (var selectedDatabase = OpenDatabase(seeded.FwDataPath))
        {
            record = new SIL.Motif.Worker.Store.AssessmentRepository(selectedDatabase).GetSelected(
                first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId);
            new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(selectedDatabase)
                .Bind(record.AssessmentId, CurrentBaselineToken(seeded.FwDataPath).SemanticIdentity);
        }
        seeded.Dispose();
        SaveAnotherEntry(seeded);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);
        AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        var later = CurrentBaselineToken(seeded.FwDataPath);
        using var database = OpenDatabase(seeded.FwDataPath);
        var bindings = new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database);
        Assert.False(bindings.MatchesBaseline(record, later));

        bindings.Bind(record.AssessmentId, later.SemanticIdentity);

        Assert.True(bindings.MatchesBaseline(record, later));
    }

    [Fact]
    public void AGrammarChangeRefusesReuseAndSaysSo()
    {
        var parser = SharedBalayCompleteParser();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        using var seeded = RestoreBalaySnapshot("balay-1s", parser, limits, out var root, out var first);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var id = first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;
        seeded.Dispose();
        SaveAnotherEntry(seeded);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);

        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
        Assert.Equal(new ParseReuseReport(0, 1, "no earlier before-evidence for this grammar"), second.Value.ParseReuse);
    }

    private static readonly string SameGrammarDigest = new('a', 64);

    private string SharedOneGrammarBalayBaParser(bool differentBytes = false) =>
        _template.SharedParser("partial-one-grammar-balay-ba",
            new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "ba", outcome = "complete" } } },
            grammarDigest: SameGrammarDigest,
            differentBytes: differentBytes);

    private SeededScratch RestoreOneGrammarSavedSnapshot(string parser, out string root, out AssessCommandResponse first)
    {
        var (fwDataPath, managedRoot, response) = _template.RestoreSnapshot(
            "partial-one-grammar-balay-ba-saved",
            parser,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default),
            ["balay"],
            reuseBefore: true,
            saveExtraEntryAfter: true);
        root = managedRoot;
        first = response;
        return new SeededScratch(fwDataPath, _template.Seeded);
    }

    [Fact]
    public void ASaveThatLeavesTheGrammarAloneParsesOnlyTheNewWords()
    {
        var parser = SharedOneGrammarBalayBaParser();
        var limits = new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default);
        using var seeded = RestoreOneGrammarSavedSnapshot(parser, out var root, out var first);
        var parsed = first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;

        var same = AssessWords(seeded, parser, root, limits, "balay");

        Assert.Equal(new ParseReuseReport(1, 0, null), same.ParseReuse);
        Assert.Contains(parsed, same.AssessmentIds);
        SaveAnotherEntry(seeded, extraEntries: 2);
        var grown = AssessWords(seeded, parser, root, limits, "balay", "ba");
        Assert.Equal(new ParseReuseReport(1, 1, null), grown.ParseReuse);
        Assert.Equal(["ba"], ParsedWordsOf(seeded, grown));
        using var database = OpenDatabase(seeded.FwDataPath);
        var repository = new AssessmentRepository(database);
        Assert.True(new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database)
            .MatchesBaseline(repository.Get(parsed), CurrentBaselineToken(seeded.FwDataPath)),
            "a Trial accepts the carried record as its before side");
    }

    [Theory]
    [InlineData("grammar")]
    [InlineData("parser")]
    [InlineData("work limit")]
    [InlineData("time limit")]
    public void AnotherSaveNeverCarriesAParseMadeUnderAnotherGrammarParserOrLimit(string changed)
    {
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        SeededScratch seeded;
        string parser;
        string root;
        if (changed == "grammar")
        {
            seeded = NewSeededScratch();
            (parser, root, limits) = PartialFixture("ba-balay", "balay", "ba");
            AssessWords(seeded, parser, root, limits with { PerWordLimit = TimeSpan.FromSeconds(3) }, "balay");
            SaveAnotherEntry(seeded);
        }
        else
        {
            parser = SharedOneGrammarBalayBaParser();
            seeded = RestoreOneGrammarSavedSnapshot(parser, out root, out _);
        }
        using var scratch = seeded;
        var nextParser = changed == "parser" ? SharedOneGrammarBalayBaParser(differentBytes: true) : parser;
        var next = changed switch
        {
            "work limit" => limits with { PerWordLimit = TimeSpan.FromSeconds(3), PerWordParserWorkLimit = 123_456 },
            "time limit" => limits,
            _ => limits with { PerWordLimit = TimeSpan.FromSeconds(3) },
        };

        var second = AssessWords(seeded, nextParser, root, next, "balay", "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Equal(["ba", "balay"], ParsedWordsOf(seeded, second));
    }

    [Fact]
    public void AWordMarkedMisspelledSinceIsParsedAgainThoughTheGrammarIsTheSame()
    {
        using var seeded = NewSeededScratch();
        var word = SeededProject.AnalysedWordForm;
        var (parser, root, limits) = PartialFixture("same-grammar-opinion-" + word, [word], grammarDigest: SameGrammarDigest);
        AssessWords(seeded, parser, root, limits, word);
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(item => item.Form.VernacularDefaultWritingSystem.Text == word);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
                () => wordform.SpellingStatus = (int)SpellingStatusStates.incorrect);
            new FwDataProjectLoader().SavePrivate(cache);
        }

        var second = AssessWords(seeded, parser, root, limits, word);

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Equal([word], ParsedWordsOf(seeded, second));
    }

    [Theory]
    [InlineData("incomplete", """{"grammarDigest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","grammarDigestSemantics":"snapshot-grammar-sha256-v1","complete":false}""")]
    [InlineData("wrong-semantics", """{"grammarDigest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","grammarDigestSemantics":"other-semantics-v9","complete":true}""")]
    [InlineData("malformed", "not json")]
    public void AnotherSaveNeverCarriesWhenDigestIsIncompleteWrongSemanticsOrMalformed(string caseName, string rawJson)
    {
        using var seeded = NewSeededScratch();
        var parser = _template.SharedParser("bad-digest-" + caseName,
            new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "ba", outcome = "complete" } } },
            grammarDigestJson: rawJson);
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        AssessWords(seeded, parser, root, limits, "balay");
        SaveAnotherEntry(seeded);

        var second = AssessWords(seeded, parser, root, limits, "balay", "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Equal(["ba", "balay"], ParsedWordsOf(seeded, second));
    }

    [Fact]
    public void ACarriedRunCountsOnlyTheWordsAskedForAndMarksTheirCasingAgain()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("casing-universe", "Balay", "balay", "ba");
        var first = AssessWords(seeded, parser, root, limits, "Balay", "ba");
        var fresh = Assert.IsType<AssessCommandResponse>(AssessCommand.AssessWithLimits(
            new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: false).Value);
        var repository = OpenRepository(seeded.FwDataPath);
        AssessmentRecord Coverage(AssessCommandResponse run) =>
            repository.Get(run.Measurements.Single(item => item.Kind == "Coverage").AssessmentId);
        Assert.Equal("Balay", Coverage(first).Words!.Single(row => row.Word == "balay").LowercaseOf);

        var merged = SIL.Motif.Commands.Assess.BeforeEvidenceMerge.Merge([Coverage(first)], Coverage(fresh))!;

        var row = Assert.Single(merged.Words!);
        Assert.Equal("balay", row.Word);
        Assert.Null(row.LowercaseOf);

        static AssessmentRecord WithCount(AssessmentRecord record, string word, int? count)
        {
            var details = (AssessmentRecordDetails.Words)record.Details;
            return record with
            {
                Details = details with
                {
                    Rows = details.Rows.Select(item => item.Word == word ? item with { OccurrenceCount = count } : item).ToArray(),
                },
            };
        }

        // A null count in the current run must not inherit an earlier run's count.
        var cleared = SIL.Motif.Commands.Assess.BeforeEvidenceMerge.Merge(
            [WithCount(Coverage(first), "balay", 5)], WithCount(Coverage(fresh), "balay", null))!;
        Assert.Null(Assert.Single(cleared.Words!).OccurrenceCount);

        // Even with the same selection and casing, a changed count must not return the earlier record verbatim.
        var updated = SIL.Motif.Commands.Assess.BeforeEvidenceMerge.Merge(
            [WithCount(Coverage(fresh), "balay", 5)], WithCount(Coverage(fresh), "balay", 7))!;
        Assert.Equal(7, Assert.Single(updated.Words!).OccurrenceCount);
    }

    private static AssessCommandResponse Ok(SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void TwoAssessRunsWithDifferentLatestRatesResolveTheSameTimeLimit()
    {
        using var seeded = NewSeededScratch();
        var (_, request, root) = NetFixture(seeded, "rate-stable");
        var slowParser = _template.SharedParser("balay-elapsed-50000",
            new { words = new[] { new { word = "balay", outcome = "complete", elapsedMs = 50_000d, parserWork = 1_000_000L } } });
        var fastParser = _template.SharedParser("balay-elapsed-1",
            new { words = new[] { new { word = "balay", outcome = "complete", elapsedMs = 1d, parserWork = 1_000_000L } } });
        // Each run sizes its net from the run before it; a run after a slow one asks for a long net.
        var typical = Ok(AssessCommand.AssessWithLimits(request, root, slowParser, null, CancellationToken.None, null));
        var afterSlow = Ok(AssessCommand.AssessWithLimits(request, root, fastParser, null, CancellationToken.None, null));
        // The latest rate is now fast, which alone would size a short net; the longer one stays.
        var afterFast = Ok(AssessCommand.AssessWithLimits(request, root, fastParser, null, CancellationToken.None, null));

        Assert.True(afterSlow.PerWordTimeLimitMs > typical.PerWordTimeLimitMs);
        Assert.Equal(afterSlow.PerWordTimeLimitMs, afterFast.PerWordTimeLimitMs);
    }

    [Fact]
    public void AnAssessAfterATrialResolvesTheTrialsLimitSoTheNextTrialReusesItsBeforeParse()
    {
        using var seeded = NewSeededScratch();
        var (_, request, root) = NetFixture(seeded, "assess-after-trial");
        var parser = _template.SharedParser("balay-elapsed-1",
            new { words = new[] { new { word = "balay", outcome = "complete", elapsedMs = 1d, parserWork = 1_000_000L } } });
        var trialLimits = SIL.Motif.Commands.JobCommands.FreezeTrialLimitsForReuse(
            new SIL.Motif.Commands.Requests.EnqueueTrialRequest(seeded.FwDataPath, "1.0", "x") { Limits = null }, parser).Value!.Limits!;
        Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, trialLimits, reuseBefore: true));

        // The latest rate now sizes a shorter net than the Trial used; the assess keeps the Trial's.
        var assessed = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, null));
        Assert.Equal((long)trialLimits.PerWordLimit!.Value.TotalMilliseconds, assessed.PerWordTimeLimitMs);
        Assert.Equal(trialLimits.PerWordParserWorkLimit, assessed.PerWordParserWorkLimit);

        var nextTrial = SIL.Motif.Commands.JobCommands.FreezeTrialLimitsForReuse(
            new SIL.Motif.Commands.Requests.EnqueueTrialRequest(seeded.FwDataPath, "1.0", "x") { Limits = null }, parser).Value!.Limits!;
        var before = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, nextTrial, reuseBefore: true));
        Assert.Equal(new ParseReuseReport(1, 0, null), before.ParseReuse);
    }

    [Fact]
    public void AnExplicitTimeLimitOrWorkLimitOverridesTheResolvedOne()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-5h", parser,
            new TrialLimits(TimeSpan.FromHours(5), ParserWorkLimit.Default), out var root, out _);
        var typed = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null),
            PerWordLimitMs: 7_000, PerWordParserWorkLimit: new ParserWorkLimit(123));

        var assessed = Ok(AssessCommand.AssessWithLimits(typed, root, parser, null, CancellationToken.None, null));

        Assert.Equal(7_000, assessed.PerWordTimeLimitMs);
        Assert.Equal(new ParserWorkLimit(123), assessed.PerWordParserWorkLimit);
    }

    [Fact]
    public void TheAssessJsonCarriesTheResolvedLimits()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-9s-555", parser,
            new TrialLimits(TimeSpan.FromSeconds(9), new ParserWorkLimit(555)), out _, out var assessed);

        var full = SIL.Motif.Commands.Assess.AssessSummary.Full(assessed);
        var page = SIL.Motif.Commands.Assess.AssessSummary.Page(assessed, 0, 10, detailed: false);

        foreach (var node in new[] { full, page })
        {
            Assert.Equal(9_000, node["perWordTimeLimitMs"]!.GetValue<long>());
            Assert.Equal(555, node["perWordParserWorkLimit"]!["work"]!.GetValue<long>());
        }
    }

    [Fact]
    public void AssessWithoutADefaultSelectionRefusesNamingTheVerbAndTheAlternative()
    {
        using var seeded = NewSeededScratch();
        var (parser, _, root) = NetFixture(seeded, "no-default");

        var outcome = AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, null), root, parser, null,
            CancellationToken.None, null);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.default-missing", outcome.Refusal!.Code);
        Assert.Contains("`motif selection set-default`", outcome.Refusal.Message);
        Assert.Contains("--all-wordforms", outcome.Refusal.Message);
    }

    [Fact]
    public void TheAssessJsonNamesTheMeasuredPopulation()
    {
        var parser = SharedBalayCompleteParser();
        using var seeded = RestoreBalaySnapshot("balay-9s-555", parser,
            new TrialLimits(TimeSpan.FromSeconds(9), new ParserWorkLimit(555)), out _, out var assessed);

        Assert.Equal(1, assessed.Population!.Count!.Value);
        foreach (var node in new[] { SIL.Motif.Commands.Assess.AssessSummary.Full(assessed),
                     SIL.Motif.Commands.Assess.AssessSummary.Page(assessed, 0, 10, detailed: false) })
        {
            var population = node["population"]!;
            Assert.Equal("pasted words", population["name"]!.GetValue<string>());
            Assert.Equal(1, population["count"]!.GetValue<int>());
            Assert.Contains("pasted-words", population["source"]!.GetValue<string>());
        }
    }

    private (string Parser, string Root, TrialLimits Limits) PartialFixture(string name, params string[] words) =>
        PartialFixture(name, words, grammarDigest: null);

    private (string Parser, string Root, TrialLimits Limits) PartialFixture(string name, string[] words, string? grammarDigest)
    {
        var key = "partial-" + name;
        var parser = _template.SharedParser(key,
            new { words = words.Select(word => new { word, outcome = "complete" }).ToArray() },
            grammarDigest: grammarDigest);
        return (parser, NewManagedRoot(), new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default));
    }

    private AssessCommandResponse AssessWords(SeededScratch seeded, string parser, string root, TrialLimits limits, params string[] words)
    {
        var result = AssessCommand.AssessWithLimits(
            new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], words, false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(result.Succeeded, JsonSerializer.Serialize(result.Refusal));
        return result.Value!;
    }

    private static string[] ParsedWordsOf(SeededScratch seeded, AssessCommandResponse response, string kind = "Coverage")
    {
        using var database = OpenDatabase(seeded.FwDataPath);
        var repository = new AssessmentRepository(database);
        return response.Measurements.Where(item => item.Kind == kind)
            .SelectMany(item => repository.Get(item.AssessmentId).Words!.Select(word => word.Word)).Order().ToArray();
    }

    [Fact]
    public void EarlierRunsServeAShorterListWhollyAndALongerOneButForTheWordsNoneHolds()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("partial-union", "balay", "ba", "tao", "buhay");
        var first = AssessWords(seeded, parser, root, limits, "balay", "ba");

        var shorter = AssessWords(seeded, parser, root, limits, "ba");
        Assert.True(shorter.ReusedEvidence);
        Assert.Equal(new ParseReuseReport(1, 0, null), shorter.ParseReuse);
        Assert.Equal(first.AssessmentIds.Order(), shorter.AssessmentIds.Order());

        var second = AssessWords(seeded, parser, root, limits, "tao");

        var dispatchedWords = new List<string>();
        var thirdOutcome = AssessCommand.AssessWithLimits(
            new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["ba", "balay", "tao"], false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: true,
            onDispatched: (words, _) => dispatchedWords.AddRange(words));
        Assert.True(thirdOutcome.Succeeded, JsonSerializer.Serialize(thirdOutcome.Refusal));
        var third = thirdOutcome.Value!;

        Assert.True(third.ReusedEvidence);
        Assert.Equal(new ParseReuseReport(3, 0, null), third.ParseReuse);
        var firstCov = first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;
        var secondCov = second.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;
        Assert.Contains(firstCov, third.ServedAssessmentIds);
        Assert.Contains(secondCov, third.ServedAssessmentIds);
        Assert.Equal(["ba", "balay", "tao"], dispatchedWords.Order(StringComparer.Ordinal).ToArray());

        // When one word is uncovered by both runs, only that residual word is parsed afresh.
        var fourth = AssessWords(seeded, parser, root, limits, "ba", "balay", "tao", "buhay");
        Assert.False(fourth.ReusedEvidence);
        Assert.Equal(new ParseReuseReport(3, 1, null), fourth.ParseReuse);
        Assert.Equal(["buhay"], ParsedWordsOf(seeded, fourth));
        Assert.Contains(firstCov, fourth.ServedAssessmentIds);
        Assert.Contains(secondCov, fourth.ServedAssessmentIds);
        Assert.Contains(firstCov, fourth.AssessmentIds);
    }

    [Fact]
    public void ADifferentParserServesNoWordsOfALongerList()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("ba-balay", "balay", "ba");
        AssessWords(seeded, parser, root, limits, "balay");
        var otherParser = _template.SharedParser("partial-ba-balay",
            new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "ba", outcome = "complete" } } },
            differentBytes: true);

        var second = AssessWords(seeded, otherParser, root, limits, "balay", "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Equal(["ba", "balay"], ParsedWordsOf(seeded, second));
    }

    [Fact]
    public void AChangedApprovalOnAServedWordDefeatsPartialReuse()
    {
        using var seeded = NewSeededScratch();
        var word = SeededProject.AnalysedWordForm;
        var (parser, root, limits) = PartialFixture("partial-approval", word, "ba");
        AssessWords(seeded, parser, root, limits, word);
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(item => item.Form.VernacularDefaultWritingSystem.Text == word);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.LangProject.DefaultUserAgent.SetEvaluation(wordform.HumanApprovedAnalyses.Single(), Opinions.noopinion));
            new FwDataProjectLoader().SavePrivate(cache);
        }

        var second = AssessWords(seeded, parser, root, limits, word, "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Equal(new[] { "ba", word }.Order(StringComparer.Ordinal), ParsedWordsOf(seeded, second));
    }

    [Fact]
    public void ALongerWordListUnderASmallerTimeLimitReusesNothing()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("ba-balay", "balay", "ba");
        AssessWords(seeded, parser, root, limits with { PerWordLimit = TimeSpan.FromSeconds(3) }, "balay");

        var second = AssessWords(seeded, parser, root, limits, "balay", "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Contains("per-word time limit", second.ParseReuse.Refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnApplyBoundRunServesAnOverlappingListOnlyWhenItsGrammarIsTheCurrentOne(bool bound)
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("partial-apply", "balay", "ba", "tao");
        var trial = AssessWords(seeded, parser, root, limits, "balay", "ba");
        // The Trial's evidence was measured on the grammar the Apply saved, not on this Baseline's earlier digest.
        SaveAnotherEntry(seeded);
        var captured = SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(seeded.FwDataPath, NoBackground: true), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var current = CurrentBaselineToken(seeded.FwDataPath);
        var earlier = JsonSerializer.Serialize(new SIL.Motif.Contract.Baselines.BaselineToken(current.ProjectIdentity,
            "sha256:" + new string('a', 64), current.ProjectionVersion, current.CapturedUtc, current.BundleDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        using (var database = OpenDatabase(seeded.FwDataPath))
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Assessments SET BaselineToken = $token";
            command.Parameters.AddWithValue("$token", earlier);
            command.ExecuteNonQuery();
            if (bound)
                new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database).BindAll(
                    trial.AssessmentIds.ToArray(), current.SemanticIdentity);
        }

        var next = AssessWords(seeded, parser, root, limits, "balay", "ba", "tao");

        Assert.Equal(bound ? new ParseReuseReport(2, 1, null) : new ParseReuseReport(0, 3, "no earlier before-evidence for this grammar"),
            next.ParseReuse);
        Assert.Equal(bound ? ["tao"] : ["ba", "balay", "tao"], ParsedWordsOf(seeded, next));
    }

    [Fact]
    public void EveryBoundRunServesItsWordsUnderItsOwnTimeLimit()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("two-limits", "balay", "ba");
        var shorter = new TrialLimits(limits.PerWordLimit / 2, limits.PerWordParserWorkLimit);
        // Bound as made: standalone retention would drop the first run when the second is stored.
        void Bind(AssessCommandResponse run)
        {
            using var database = OpenDatabase(seeded.FwDataPath);
            new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database).BindAll(
                [.. run.AssessmentIds], CurrentBaselineToken(seeded.FwDataPath).SemanticIdentity);
        }
        Bind(AssessWords(seeded, parser, root, limits, "balay"));
        Bind(AssessWords(seeded, parser, root, shorter, "ba"));

        var underShorter = AssessWords(seeded, parser, root, shorter, "balay", "ba");
        Assert.Equal(new ParseReuseReport(1, 1, null), underShorter.ParseReuse);
        Assert.Equal(["balay"], ParsedWordsOf(seeded, underShorter));

        var underLonger = AssessWords(seeded, parser, root, limits, "balay", "ba");
        Assert.Equal(new ParseReuseReport(2, 0, null), underLonger.ParseReuse);
    }

    [Fact]
    public void TheGateJoinKeepsAWholeRunForAShorterListAndCountsWordsNoRunHolds()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("gate-join", "balay", "ba", "tao");
        var wide = AssessWords(seeded, parser, root, limits, "balay", "ba");
        var repository = OpenRepository(seeded.FwDataPath);
        var before = repository.Get(wide.Measurements.Single(item => item.Kind == "Correctness").AssessmentId);
        AssessmentRecord Candidate(params string[] words) => repository.Get(Assert.IsType<AssessCommandResponse>(
            AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], words, false, null)),
                root, parser, null, CancellationToken.None, limits, reuseBefore: false).Value)
            .Measurements.Single(item => item.Kind == "Correctness").AssessmentId);

        var shorter = SIL.Motif.Commands.Assess.BeforeEvidenceMerge.MergeCorrectness([before], Candidate("ba"), out var none);
        Assert.NotNull(shorter);
        Assert.Equal(0, none);
        Assert.Equal(["ba"], shorter!.Words!.Select(word => word.Word));

        var longer = SIL.Motif.Commands.Assess.BeforeEvidenceMerge.MergeCorrectness([before], Candidate("balay", "ba", "tao"), out var missing);
        Assert.NotNull(longer);
        Assert.Equal(1, missing);
    }

    private (string Parser, AssessRequest Request, string Root) NetFixture(SeededScratch seeded, string name)
    {
        _ = name;
        return (SharedBalayCompleteParser(),
            new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null)),
            NewManagedRoot());
    }

    private SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptedSafetyNet AdoptNet(SeededScratch seeded, TrialLimits limits, string parser)
    {
        using var database = OpenDatabase(seeded.FwDataPath);
        return SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(
            database, CurrentBaselineToken(seeded.FwDataPath), limits, parser);
    }

    private static SIL.Motif.Contract.Baselines.BaselineToken CurrentBaselineToken(string fwDataPath)
    {
        var project = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        using var database = OpenDatabase(fwDataPath);
        return new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrentPublished(ProjectWorkspaceKey.Compute(project))!.Token;
    }

    [Fact]
    public void BeforeWithoutCorrectnessReusesVerifiedEvidence()
    {
        using var seeded = NewSeededScratch();
        var parser = SharedBalayCompleteParser();
        var scope = new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
            "default", "all", "pangloss", ["Coverage"], TimeSpan.FromSeconds(1));
        var config = new SIL.Motif.Host.Config.ProjectConfiguration([scope], gateOnRegression: false);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(config));
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var id = first.Value!.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;
        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal([id], second.Value!.AssessmentIds);
    }

    [Fact]
    public void ChangedBeforeInputsCauseANewAssessment()
    {
        var parser = SharedBalayCompleteParser();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        using var seeded = RestoreBalaySnapshot("balay-1s", parser, limits, out var root, out var first);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var id = first.Measurements.Single(item => item.Kind == "Coverage").AssessmentId;

        {
            using var database = OpenDatabase(seeded.FwDataPath);
            var assessments = new AssessmentRepository(database);
            var record = assessments.Get(id);
            var token = CurrentBaselineToken(seeded.FwDataPath);
            var selection = record.Selection;
            var baseScope = ScopeCodec.ReadTrial(record.ScopeJson, "test");
            var collect = baseScope.Collect.Count == 0 ? [AssessmentKind.Coverage] : baseScope.Collect;
            var scope = new AssessmentScope.Words(baseScope.Words, collect, baseScope.PerWordLimit, baseScope.PerWordParserWorkLimit);

            void AssertReused(string after)
            {
                var decision = BeforeAssessmentReuse.Find(database, assessments, token, selection, scope, seeded.Cache, parser, CancellationToken.None);
                Assert.True(decision.AssessmentId == id, $"{after}: expected reuse of {id}, got '{decision.AssessmentId}' ({decision.Refusal})");
            }

            // Positive baseline: identical inputs reuse the first assessment.
            AssertReused("initial");

            void AssertNoReuse(SIL.Motif.Host.Corpus.Selection nextSelection, AssessmentScope.Words nextScope, string nextParser,
                string expectedRefusal, string caseName)
            {
                var decision = BeforeAssessmentReuse.Find(database, assessments, token, nextSelection, nextScope, seeded.Cache, nextParser, CancellationToken.None);
                Assert.NotEqual(id, decision.AssessmentId);
                Assert.True(decision.Refusal is not null && decision.Refusal.Contains(expectedRefusal, StringComparison.Ordinal),
                    $"{caseName}: expected refusal containing '{expectedRefusal}', got '{decision.Refusal}'");
            }

            var otherSelection = SIL.Motif.Host.Corpus.Selection.Create(token.ProjectIdentity, ["mutu"]);
            AssertNoReuse(otherSelection, new AssessmentScope.Words(["mutu"], collect, baseScope.PerWordLimit, baseScope.PerWordParserWorkLimit), parser,
                "covers a different word list", "selection");
            AssertNoReuse(selection, new AssessmentScope.Words(baseScope.Words, collect, TimeSpan.FromMilliseconds(500), baseScope.PerWordParserWorkLimit), parser,
                "per-word time limit", "time-limit");
            AssertNoReuse(selection, new AssessmentScope.Words(baseScope.Words, collect, baseScope.PerWordLimit, new ParserWorkLimit(100)), parser,
                "parser work limit", "work-limit");

            var otherHashParser = SharedBalayCompleteParser(differentBytes: true);
            AssertNoReuse(selection, scope, otherHashParser, "different parser", "parser-hash");

            var versionFile = Path.Combine(Path.GetDirectoryName(parser)!, "_fake-pangloss-version");
            try
            {
                File.WriteAllText(versionFile, "pangloss 99.1.0");
                AssertNoReuse(selection, scope, parser, "different parser", "parser-version");
            }
            finally
            {
                if (File.Exists(versionFile)) File.Delete(versionFile);
            }
            AssertReused("after deleting version override");

            var tsvPath = record.Invocation!.TsvPath!;
            var tsvBytes = File.ReadAllBytes(tsvPath);
            try
            {
                File.AppendAllText(tsvPath, "corruption");
                AssertNoReuse(selection, scope, parser, "missing or changed", "artifact");
            }
            finally
            {
                File.WriteAllBytes(tsvPath, tsvBytes);
            }
            AssertReused("after restoring tsv");

            var analysesPath = record.Invocation.AnalysesPath!;
            var analysesBytes = File.ReadAllBytes(analysesPath);
            try
            {
                File.Delete(analysesPath);
                AssertNoReuse(selection, scope, parser, "stored evidence could not be read", "missing-artifact");
            }
            finally
            {
                File.WriteAllBytes(analysesPath, analysesBytes);
            }
            AssertReused("after restoring analyses");

            string originalEvidence;
            using (var connection = database.OpenConnection())
            using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT EvidenceJson FROM AssessmentInvocations WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);";
                read.Parameters.AddWithValue("$id", id);
                originalEvidence = (string)read.ExecuteScalar()!;
            }
            void UpdateEvidence(string sql)
            {
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("$id", id);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            void RestoreEvidence(string after)
            {
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);";
                command.Parameters.AddWithValue("$json", originalEvidence);
                command.Parameters.AddWithValue("$id", id);
                Assert.Equal(1, command.ExecuteNonQuery());
                AssertReused(after);
            }

            UpdateEvidence("UPDATE AssessmentInvocations SET EvidenceJson = json_set(EvidenceJson, '$.ApprovedExpectationsSha256', 'different') WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);");
            AssertNoReuse(selection, new AssessmentScope.Words(baseScope.Words, collect, baseScope.PerWordLimit, baseScope.PerWordParserWorkLimit), parser,
                "approved expectations", "expectations");
            RestoreEvidence("after restoring expectations");

            UpdateEvidence("UPDATE AssessmentInvocations SET EvidenceJson = json_set(EvidenceJson, '$.GrammarExportFormat.Version', 2) WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);");
            AssertNoReuse(selection, scope, parser, "grammar export format", "grammar-format");
            RestoreEvidence("after restoring grammar-format");

            UpdateEvidence("UPDATE AssessmentInvocations SET EvidenceJson = json_remove(EvidenceJson, '$.GrammarExportFormat') WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);");
            AssertNoReuse(selection, scope, parser, "grammar export format", "missing-grammar-format");
            RestoreEvidence("after restoring missing-grammar-format");
        }

        seeded.Dispose();
        SaveAnotherEntry(seeded);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);
        var afterBaseline = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits,
            reuseBefore: true);
        Assert.True(afterBaseline.Succeeded, afterBaseline.Refusal?.Message);
        Assert.DoesNotContain(id, afterBaseline.Value!.AssessmentIds);
    }

    [Fact]
    public void FirstRunCapturesABaselineAndRecordsAnAssessmentPerCollectedKind()
    {
        using var seeded = NewSeededScratch();
        var invoker = NewInvoker();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        var response = outcome.Value!;
        Assert.False(response.Baseline.ReusedExistingBytes);
        Assert.Single(response.AssessmentIds);
        Assert.Null(response.GrammarWarnings);

        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Single(repository.ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void AnAssessIsSmallByItsWholeSelectionSoALargeRunsShortRetryIsNot(int count, bool small)
    {
        using var seeded = NewSeededScratch();
        var lanes = new List<bool>();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds)
        {
            EmitProgress = _ => lanes.Add(PanGlossInvoker.JobClassFor(
                new PanGlossRequest.Batch(seeded.FwDataPath, ["motifa"], TimeSpan.FromSeconds(10))) == PanGlossJobClass.Small),
        };

        AssessCommand.Run(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [],
            [.. Enumerable.Range(0, count).Select(i => "w" + i)], false, null)), NewManagedRoot(), assessor,
            NewInvoker(), null, CancellationToken.None);

        Assert.Equal([small], lanes);
    }

    [Fact]
    public void ACapitalisedSelectionWordIsAssessedWithItsLowercaseWordformAsARowOfItsOwn()
    {
        using var seeded = NewSeededScratch();
        var parser = SharedBalayCompleteParser();
        using var invoker = new PanGlossInvoker(parser,
            new MachinePanGlossQueue(["Local\\MotifAssessLowercase-" + Guid.NewGuid().ToString("N")]));
        var assessor = new PanGlossAssessor(new AssessmentRunStore(WorkspaceOwnership.Bootstrap(NewManagedRoot())), invoker);
        var progress = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["Balay"], false, null)), NewManagedRoot(), assessor, invoker,
            progress.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var words = outcome.Value!.Words;
        Assert.Equal(["Balay", "balay"], words.Select(word => word.Word));
        Assert.Equal(["no-analysis", "analysed"], words.Select(word => word.Outcome));
        Assert.All(words, word => Assert.True(word.StoredAnalysesAvailable));
        Assert.Equal(["Balay"], OpenRepository(seeded.FwDataPath).Get(outcome.Value.AssessmentIds[0]).Selection.Words);
        Assert.All(progress.Where(item => item.Stage == AssessmentStage.Parsing), item => Assert.Equal((int?)2, item.Total));
    }

    [Fact]
    public void LimitEstimateUsesTheDocumentedTypicalMachineRateWithoutStoredStatistics()
    {
        using var seeded = NewSeededScratch();

        var rate = SelectionLimitEstimateQuery.ReadParserAttemptRate(seeded.FwDataPath);

        Assert.True(rate.Succeeded, rate.Refusal?.Message);
        Assert.True(rate.Value!.IsTypicalMachine);
        Assert.Equal(ParserWorkLimitEstimator.TypicalMachineMillisecondsPerAttempt,
            rate.Value.MillisecondsPerAttempt);
        var estimate = ParserWorkLimitEstimator.Calculate(ParserWorkLimit.Default, rate.Value);
        Assert.NotNull(estimate);
        Assert.Equal(800, estimate.EstimatedMilliseconds);
        Assert.Equal(8_000, estimate.PerWordTimeLimitMs);
    }

    [Fact]
    public void LimitEstimateUsesTheLatestStoredCoverageRate()
    {
        using var seeded = NewSeededScratch();
        // 2,000 ms over 1,000 parser work is 200 ms for each 100-work attempt.
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.Coverage => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, "motifa", 2000, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete")
                {
                    ParserWork = 1000,
                    Morphology = new ParseWordEvidence(
                        SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, "motifa", 2000,
                        false, false, false, [], []),
                }],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
        };
        var measured = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null)), NewManagedRoot(), assessor,
            NewInvoker(), null, CancellationToken.None);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);

        var rate = SelectionLimitEstimateQuery.ReadParserAttemptRate(seeded.FwDataPath);

        Assert.True(rate.Succeeded, rate.Refusal?.Message);
        Assert.False(rate.Value!.IsTypicalMachine);
        Assert.Equal(200m, rate.Value.MillisecondsPerAttempt);
        var estimate = ParserWorkLimitEstimator.Calculate(new ParserWorkLimit(400), rate.Value);
        Assert.NotNull(estimate);
        Assert.Equal(800m, estimate.EstimatedMilliseconds);
        Assert.Equal(8_000, estimate.PerWordTimeLimitMs);
    }

    [Fact]
    public void SavingNoParserWorkLimitStoresNoTimeLimitAndTheDefaultRunUsesNoTimeLimit()
    {
        using var seeded = NewSeededScratch();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [], ["motifa"], null, ParserWorkLimit.Unbounded));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        Assert.Null(saved.Value!.Selection!.PerWordLimitMs);

        AssessmentScope.Words? observedScope = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.Coverage => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete")],
                null, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Unbounded }),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) =>
            {
                observedScope = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            },
        };

        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(), assessor,
            NewInvoker(), null, CancellationToken.None);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.Null(observedScope!.PerWordLimit);
        Assert.Equal(ParserWorkLimit.Unbounded, observedScope.PerWordParserWorkLimit);
    }

    [Fact]
    public void DefaultCollectionIsWordKindsEvenWhenTheAssessorAlsoSupportsPhonologyExamples()
    {
        using var seeded = NewSeededScratch();
        AssessmentScope.Words? observedScope = null;
        var assessor = new FakeAssessor("fake-assessor", [.. CollectedKinds, AssessmentKind.PhonologyExamples], kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete")],
                    null, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Unbounded })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) =>
            {
                observedScope = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            },
        };

        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["motifa"],
            false, null), null, null), NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.DoesNotContain(AssessmentKind.PhonologyExamples, observedScope!.Collect);
        Assert.Contains(AssessmentKind.Coverage, observedScope.Collect);
    }

    [Fact]
    public void SetLimitsPreservesSelectionInputsAndRefusesAStaleRevision()
    {
        using var seeded = NewSeededScratch();
        var created = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], ["motifa"],
            SelectionLimitPolicy.Explicit(new ParserWorkLimit(321), 750)));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var original = created.Value!.Selection!;

        var changed = SelectionCommands.SetLimits(new SetSelectionLimitsRequest(
            seeded.FwDataPath, original.Name, original.Revision,
            SelectionLimitPolicy.Estimated(new ParserWorkLimit(654))));

        Assert.True(changed.Succeeded, changed.Refusal?.Message);
        Assert.Equal(original.TextIds, changed.Value!.TextIds);
        Assert.Equal(original.AddedWords, changed.Value.AddedWords);
        Assert.Equal(original.Name, changed.Value.Name);
        Assert.Equal(SelectionTimeLimitMode.Estimated, changed.Value.Limits.TimeMode);
        Assert.Null(changed.Value.Limits.ExplicitPerWordLimitMs);
        Assert.Equal(new ParserWorkLimit(654), changed.Value.Limits.PerWordParserWorkLimit);
        Assert.Equal("2", changed.Value.Revision);

        var stale = SelectionCommands.SetLimits(new SetSelectionLimitsRequest(
            seeded.FwDataPath, original.Name, original.Revision,
            SelectionLimitPolicy.Explicit(new ParserWorkLimit(777), 900)));

        Assert.False(stale.Succeeded);
        Assert.Equal("selection.revision-conflict", stale.Refusal!.Code);
        var read = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(seeded.FwDataPath));
        Assert.Equal("2", read.Value!.Selection!.Revision);
        Assert.Equal(new ParserWorkLimit(654), read.Value.Selection.Limits.PerWordParserWorkLimit);
    }

    [Fact]
    public void OverviewReportsSavedSelectionCountsBeforeTheFirstBaseline()
    {
        using var seeded = NewSeededScratch();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Pasted words", [], ["motifa"]));

        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var overview = OverviewCommand.Overview(new OverviewRequest(seeded.FwDataPath));

        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.Null(overview.Value!.BaselineToken);
        Assert.Equal(1, overview.Value.SelectionWordCount);
        Assert.Equal(0, overview.Value.SelectionTextCount);
        Assert.Equal(1, overview.Value.SelectionAddedWordCount);
        Assert.Equal(0, overview.Value.TextOccurrenceCount);
    }

    [Fact]
    public void DefaultSelectionFeedsAssessAndOverview()
    {
        using var seeded = NewSeededScratch();
        var set = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], [], 1200, new ParserWorkLimit(4321)));

        Assert.True(set.Succeeded, set.Refusal?.Message);
        var read = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(seeded.FwDataPath));
        Assert.Equal("Default", read.Value!.Selection!.Name);
        Assert.Equal([seeded.Seeded.TextId], read.Value.Selection.TextIds);

        AssessmentScope.Words? observedScope = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.Coverage => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 99, SIL.Motif.Host.Parser.WordOutcome.Capped, "partial"),
                 new(1, SeededProject.UnanalysedWordForm, 15, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) =>
            {
                observedScope = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            },
        };
        var invoker = new FakeInvoker
        {
            Respond = request => throw new InvalidOperationException(
                $"Assessment must not launch a second PanGloss invocation ({request.Subcommand})."),
        };

        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(), assessor,
            invoker, null, CancellationToken.None);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.Equal(TimeSpan.FromMilliseconds(1200), observedScope!.PerWordLimit);
        Assert.Equal(4321, observedScope.PerWordParserWorkLimit);
        Assert.Equal([SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm], assessed.Value!.Selection.Words);
        var parseAssessment = assessed.Value.AssessmentIds
            .Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKind.Coverage.ToStoredKind());
        var parseWords = parseAssessment.Words!;
        Assert.Equal(parseWords.Select(word => word.ProjectStanding),
            assessed.Value.Words.Select(word => word.ProjectStanding));
        Assert.Equal(parseWords.Select(word => word.ReadingGrades),
            assessed.Value.Words.Select(word => word.ReadingGrades));
        Assert.StartsWith("1 search completed; 1 incomplete", assessed.Value.CompletionSummary, StringComparison.Ordinal);

        var renamed = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Renamed default", [seeded.Seeded.TextId], []));
        Assert.True(renamed.Succeeded, renamed.Refusal?.Message);
        File.SetLastWriteTimeUtc(seeded.FwDataPath,
            assessed.Value.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);
        var fieldWorksSave = new DateTimeOffset(File.GetLastWriteTimeUtc(seeded.FwDataPath), TimeSpan.Zero);
        var overview = OverviewCommand.Overview(new OverviewRequest(seeded.FwDataPath));
        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.Equal(fieldWorksSave, overview.Value!.LastFieldWorksSaveUtc);
        Assert.Equal(assessed.Value.Baseline.SourceLastWriteUtc, overview.Value.BaselineSourceLastWriteUtc);
        Assert.True(overview.Value.IsStale);
        Assert.Equal(parseAssessment.AssessmentId, overview.Value.AssessmentId);
        Assert.Equal(2, overview.Value!.SelectionWordCount);
        Assert.Equal(1, overview.Value.SelectionTextCount);
        Assert.Equal(0, overview.Value.SelectionAddedWordCount);
        Assert.Equal(2, overview.Value.TextOccurrenceCount);
        Assert.Equal(new OverviewGrammarCounts(0, 0, 0), overview.Value.GrammarCounts);
        Assert.Equal(1, overview.Value.TextCoverage.UnknownWords);
        Assert.Equal(1, overview.Value.Accuracy.UnknownWords);
        Assert.Equal(0, overview.Value.Accuracy.Violations);
        Assert.Null(overview.Value.Warnings);
        Assert.Equal(99, overview.Value.Timing.Percentile95Ms);

        Assert.Empty(invoker.Requests);
    }

    [Fact]
    public void UsesReadsTheDefaultSelectionsStoredAnalysesByIdentity()
    {
        using var seeded = NewSeededScratch();
        Assert.Equal("uses.no-assessment", ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            Words: [SeededProject.AnalysedWordForm])).Refusal?.Code);
        var assessed = AssessForUses(seeded);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var parseAssessmentId = assessed.Value!.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKind.Coverage.ToStoredKind()).AssessmentId;
        var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Assessment!;
        var first = evidence.Words.Single(word => word.Word == SeededProject.AnalysedWordForm)
            .StoredAnalyses.Single().Morphs[0];
        Assert.Equal(_pristine.Seed.FirstLexemeFormId.ToString("D"), first.AllomorphId, ignoreCase: true);

        var uses = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            ObjectUseRef.ForMorpheme(first),
            [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm, "absent"]));

        Assert.True(uses.Succeeded, uses.Refusal?.Message);
        Assert.Equal(parseAssessmentId, uses.Value!.AssessmentId);
        Assert.Equal([(SeededProject.AnalysedWordForm, "Lost")],
            uses.Value.Uses!.Words.Select(word => (word.Row.Word, word.Row.Meaning)));
        Assert.Empty(uses.Value.Shared!);
        Assert.Equal(["absent"], uses.Value.UnknownWords);
        var otherEntry = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            new ObjectUseRef { AllomorphId = _pristine.Seed.SecondLexemeFormId.ToString("D"), GrammaticalInfoId = first.GrammaticalInfoId }));
        Assert.Empty(otherEntry.Value!.Uses!.Words);
        Assert.Equal("uses.invalid-request",
            ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath, new ObjectUseRef { Label = "kat" })).Refusal?.Code);
    }

    [Fact]
    public void UsesReadsAMorphemesFactsFromTheBaselineAndNamesAStemsEntry()
    {
        using var seeded = NewSeededScratch();
        var entryKey = _pristine.Seed.FirstEntryId.ToString("D");
        var assessed = AssessForUses(seeded);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var first = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Assessment!.Words
            .Single(word => word.Word == SeededProject.AnalysedWordForm).StoredAnalyses.Single().Morphs[0];

        var uses = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath, ObjectUseRef.ForMorpheme(first)));

        Assert.True(uses.Succeeded, uses.Refusal?.Message);
        var facts = uses.Value!.Facts!;
        Assert.Equal((SeededProject.FirstForm, "stem"), (facts.Entry!.Headword, facts.Entry.MorphType));
        Assert.Equal(("Lexicon Edit", entryKey), (facts.Entry.FieldWorks!.ToolName, facts.Entry.FieldWorks.ObjectId));
        Assert.Equal("lexiconEdit", FieldWorksLinks.ToolOf(facts.Entry.FieldWorks.Link));
        Assert.Equal([("1", SeededProject.FirstGloss)], facts.Senses.Select(sense => (sense.Number, sense.Gloss)));
        Assert.Equal(("stem", "SeededNoun"), (facts.GrammaticalInfo!.Kind, facts.GrammaticalInfo.Category!.Name));
        Assert.Equal([(SeededProject.FirstForm, true)], facts.Allomorphs.Select(allomorph => (allomorph.Form, allomorph.IsAsked)));

        var named = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            ObjectUseRef.ForMorpheme(first) with { TimingKind = "morph_rule", TimingKey = "mrule#0:Verb template" }));
        Assert.Equal("mrule#0:Verb template", named.Value!.Ref!.TimingKey);
        var words = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath, Words: [SeededProject.AnalysedWordForm]));
        Assert.Null(words.Value!.Facts);
        var absent = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            new ObjectUseRef { AllomorphId = Guid.NewGuid().ToString("D") }));
        Assert.Null(absent.Value!.Facts);
    }

    [Fact]
    public void InspectResolvesAnAuthoredLexicalEntryFromTimingToItsBaselineFacts()
    {
        using var seeded = NewSeededScratch();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(seeded.FwDataPath), NewManagedRoot()).Succeeded);
        var entryKey = _pristine.Seed.FirstEntryId.ToString("D");
        var key = new TraceTimingKey("lex_entry", entryKey);

        var inspected = InspectQuery.Query(new InspectRequest(seeded.FwDataPath,
            InspectorSubject.Rule(key, identityQuality: "authored")));

        Assert.True(inspected.Succeeded, inspected.Refusal?.Message);
        var response = inspected.Value!;
        Assert.Equal(InspectorResolution.Resolved, response.Resolution);
        Assert.Equal(InspectorSectionStatus.Available, response.Facts.Status);
        Assert.Equal(entryKey, response.Facts.Value!.Entry!.Id);
        Assert.Equal(SeededProject.FirstForm, response.Facts.Value.Entry.Headword);
        Assert.Equal("Lexicon Edit", response.Facts.Value.Entry.FieldWorks!.ToolName);
        Assert.Equal(key, response.TimingKey);
    }

    [Fact]
    public void InspectReadsAMorphemesBaselineFactsBeforeAnyParseAllWords()
    {
        using var seeded = NewSeededScratch();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(seeded.FwDataPath), NewManagedRoot()).Succeeded);
        var entryKey = _pristine.Seed.FirstEntryId.ToString("D");

        var inspected = InspectQuery.Query(new InspectRequest(seeded.FwDataPath,
            InspectorSubject.Morpheme(_pristine.Seed.FirstLexemeFormId.ToString("D"), null, SeededProject.FirstForm, identityQuality: "authored")!));

        Assert.True(inspected.Succeeded, inspected.Refusal?.Message);
        var response = inspected.Value!;
        Assert.Equal(InspectorResolution.Resolved, response.Resolution);
        Assert.Null(response.AssessmentId);
        Assert.Equal(CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Baseline!.Token.BundleDigest,
            response.BaselineDigest);
        Assert.Equal(InspectorSectionStatus.Available, response.Facts.Status);
        Assert.Equal(SeededProject.FirstForm, response.Facts.Value!.Entry!.Headword);
        Assert.Equal(new TraceTimingKey("lex_entry", entryKey), response.TimingKey);
        Assert.Equal(InspectorSectionStatus.Absent, response.Uses.Status);
        Assert.Contains("Parse all words", response.Uses.Reason, StringComparison.Ordinal);
        Assert.Equal(InspectorSectionStatus.Absent, response.Warnings.Status);
    }

    [Fact]
    public void InspectNeverJoinsOneEntrysAllomorphToAnothersGrammaticalInfoNorFillsAnIdItCouldNotFind()
    {
        using var seeded = NewSeededScratch();
        Assert.True(AssessForUses(seeded).Succeeded);
        var first = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Assessment!.Words
            .Single(word => word.Word == SeededProject.AnalysedWordForm).StoredAnalyses.Single().Morphs[0];
        InspectResponse Inspect(InspectorSubject subject)
        {
            var outcome = InspectQuery.Query(new InspectRequest(seeded.FwDataPath, subject));
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            return outcome.Value!;
        }

        var mixed = Inspect(InspectorSubject.Morpheme(_pristine.Seed.SecondLexemeFormId.ToString("D"), first.GrammaticalInfoId, identityQuality: "authored")!);
        Assert.Equal(InspectorResolution.Contradictory, mixed.Resolution);
        Assert.Equal(InspectorSectionStatus.Absent, mixed.Facts.Status);
        Assert.Null(mixed.Facts.Value);
        Assert.Equal(InspectorSectionStatus.Available, mixed.Uses.Status);
        Assert.Empty(mixed.Uses.Value!.Words);
        Assert.Null(mixed.TimingKey);

        var missing = Inspect(InspectorSubject.Morpheme(first.AllomorphId, Guid.NewGuid().ToString("D"), identityQuality: "authored")!);
        Assert.Equal(InspectorResolution.NotInBaseline, missing.Resolution);
        Assert.Null(missing.Facts.Value);

        var whole = Inspect(InspectorSubject.Morpheme(first)!);
        Assert.Equal(InspectorResolution.Resolved, whole.Resolution);
        Assert.Equal([(SeededProject.AnalysedWordForm, "Lost")],
            whole.Uses.Value!.Words.Select(word => (word.Row.Word, word.Row.Meaning)));

        var rule = Inspect(InspectorSubject.Rule(new TraceTimingKey("morph_rule", "mrule#0:Verb template"), "Verb template",
            identityQuality: "structural"));
        Assert.Equal(InspectorResolution.NotAuthored, rule.Resolution);
        Assert.Equal(InspectorSectionStatus.Absent, rule.Facts.Status);
        Assert.Equal(InspectorSectionStatus.Unsupported, rule.Uses.Status);

        var slot = Inspect(new InspectorSubject(InspectorSubjectKind.Slot) { ObjectId = Guid.NewGuid().ToString("D") });
        Assert.Equal(InspectorResolution.Unsupported, slot.Resolution);
        Assert.Equal(InspectorSectionStatus.Unsupported, slot.Facts.Status);
        Assert.Null(slot.TimingKey);
    }

    [Fact]
    public void MissingInvocationEvidenceRefusesBeforeRecordingAssessments()
    {
        using var seeded = NewSeededScratch();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(),
            new FakeAssessor("missing-evidence", CollectedKinds), NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.invocation-inconsistent", outcome.Refusal!.Code);
        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Fact]
    public void InvocationEvidenceProducesAQueryableRetainedAggregateWithSelectionDescriptor()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds)
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate)
        };

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath,
                new SelectionRequest(false, [], ["motifa"], false, null)), NewManagedRoot(), assessor,
            NewInvoker(), onProgress: null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.NotEmpty(response.InvocationId);
        Assert.All(response.Measurements, measurement =>
            Assert.Equal(response.InvocationId, measurement.InvocationId));
        Assert.NotNull(response.SelectionDescriptor);
        Assert.Equal(["motifa"], response.SelectionDescriptor!.PastedWords);

        var project = new ProjectLocator(Path.GetFullPath(seeded.FwDataPath),
            Path.GetFileNameWithoutExtension(seeded.FwDataPath));
        using var database = MotifDatabase.OpenOwned(
            ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var retained = new RetainedInvocationRepository(database).Get(response.InvocationId!);
        Assert.Equal(response.InvocationId, retained.InvocationId);
        Assert.Single(retained.Members);
        Assert.Single(retained.Assessments);
        Assert.All(retained.Assessments, assessment =>
            Assert.Equal(response.InvocationId, assessment.Invocation!.InvocationId));
        Assert.All(retained.Assessments, assessment =>
            Assert.Equal(assessment.Invocation!.SourceBytesSha256, assessment.GrammarSourceSha256));
        var listed = new RetainedInvocationRepository(database).List(retained.ProjectKey);
        Assert.All(listed.Single().Assessments, assessment => Assert.Null(assessment.Words));
        Assert.Equal(response.Baseline.Token, retained.BaselineToken);
    }


    [Fact]
    public void PartialFindingsRemainIncompleteInTheResponseAndStoredWord()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 700, SIL.Motif.Host.Parser.WordOutcome.Capped, "partial-match"),
                     new(1, "motifb", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                 : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate)
        };
        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb"], false, null)), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.StartsWith("1 search completed; 1 incomplete", response.CompletionSummary);
        Assert.True(response.Words[0].IsIncomplete);
        Assert.StartsWith("INCOMPLETE", response.Words[0].CompletionStatus);
        Assert.False(response.Words[1].IsIncomplete);
        var timing = response.Measurements.Single(item => item.Kind == "Coverage");
        var stored = OpenRepository(seeded.FwDataPath).Get(timing.AssessmentId).Words!;
        Assert.Equal("capped", stored[0].Outcome);
        Assert.Empty(stored[0].Analyses);
    }

    // The project's default scope chooses the kinds; Coverage is always collected because Assess reports it.
    [Theory]
    [InlineData("Coverage", "Coverage", null)]
    [InlineData("Coverage,Correctness", null, "Correctness")]
    [InlineData("Coverage,Bogus", null, "Bogus")]
    public void TheProjectScopesCollectListChoosesWhatAssessCollects(string collect, string? expected, string? refusedKind)
    {
        using var seeded = NewSeededScratch();
        var configured = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
                SIL.Motif.Host.Config.AssessmentScopeConfiguration.DefaultName, "all", "pangloss", collect.Split(','),
                TimeSpan.FromMilliseconds(2500), perWordParserWorkLimit: 500000)],
            gateOnRegression: false);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(configured));
        AssessmentScope.Words? seen = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    2500, seeded.FwDataPath, []) { PerWordParserWorkLimit = 500000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) =>
            {
                seen = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            }
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null), null, null), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        if (refusedKind is not null)
        {
            Assert.False(outcome.Succeeded);
            Assert.Contains(refusedKind, outcome.Refusal!.Message, StringComparison.Ordinal);
            Assert.Null(seen);
            return;
        }
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(expected!.Split(','), seen!.Collect.Select(kind => kind.ToString()));
    }

    [Theory]
    [InlineData(null, null, null, 50_000_000, 200_000)]
    [InlineData(4000, 15_000_000, null, 15_000_000, 4000)]
    [InlineData(4000, 15_000_000, 75_000_000, 75_000_000, 4000)]
    public void TheRunUsesRequestLimitsBeforeProjectConfiguredLimits(
        int? requestedMs, int? selectionParserWorkLimit, int? requestParserWorkLimit, int expectedParserWorkLimit, int expectedMs)
    {
        using var seeded = NewSeededScratch();
        var configured = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
                SIL.Motif.Host.Config.AssessmentScopeConfiguration.DefaultName, "all", "pangloss", [],
                TimeSpan.FromMilliseconds(2500), perWordParserWorkLimit: 50_000_000)],
            gateOnRegression: false);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(configured));
        AssessmentScope.Words? seen = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    requestedMs ?? 2500, seeded.FwDataPath, []) { PerWordParserWorkLimit = expectedParserWorkLimit })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) =>
            {
                seen = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            }
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null,
                PerWordParserWorkLimit: selectionParserWorkLimit is { } selectionSteps ? new ParserWorkLimit(selectionSteps) : null),
            requestedMs,
            requestParserWorkLimit is { } requestSteps ? new ParserWorkLimit(requestSteps) : null), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), seen!.PerWordLimit);
        Assert.Equal(expectedParserWorkLimit, seen.PerWordParserWorkLimit);
    }

    [Fact]
    public void AWordWithReadingsThatAlsoHitALimitCountsAsIncomplete()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 1010, SIL.Motif.Host.Parser.WordOutcome.Analysed, "found-then-stopped")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, "motifa", 1010, false, true, false,
                            [new ParseAnalysis([
                                new("11111111-1111-1111-1111-111111111111",
                                    "22222222-2222-2222-2222-222222222222", null, null)])], [])
                    },
                     new(1, "motifb", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate)
        };
        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb"], false, null)), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        // The readings it found are real, but the search stopped early, so more may exist: Statistics agrees.
        Assert.Equal("analysed", response.Words[0].Outcome);
        Assert.True(response.Words[0].IsIncomplete);
        Assert.Equal("INCOMPLETE — parsing did not finish (time safety net)", response.Words[0].CompletionStatus);
        Assert.StartsWith("1 search completed; 1 incomplete", response.CompletionSummary);
    }

    [Fact]
    public void ResponseRetainsOrderedReadingsPartialEvidenceAndSharedGrammarWarnings()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 15, SIL.Motif.Host.Parser.WordOutcome.Analysed, "reading")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, "motifa", 15, false, false, false,
                            [
                                new ParseAnalysis([
                                    new("11111111-1111-1111-1111-111111111111",
                                        "22222222-2222-2222-2222-222222222222", null, "guess-a"),
                                    new("33333333-3333-3333-3333-333333333333",
                                        "44444444-4444-4444-4444-444444444444",
                                        "55555555-5555-5555-5555-555555555555", null)]),
                                new ParseAnalysis([
                                    new("66666666-6666-6666-6666-666666666666",
                                        "77777777-7777-7777-7777-777777777777", null, null),
                                ]),
                            ], [])
                    },
                    new(1, "motifb", 700, SIL.Motif.Host.Parser.WordOutcome.Capped, "partial")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 1, "motifb", 700, true, false, false,
                            [new ParseAnalysis([
                                new("88888888-8888-8888-8888-888888888888",
                                    "99999999-9999-9999-9999-999999999999", null, null),
                            ])], [])
                    },
                    new(2, "motifc", 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "unavailable")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 2, "motifc", 5, false, false, false, [],
                            ["source identity unavailable"])
                    },
                    new(3, "motifd", 5, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "-") ,
                    new(4, "motife", 0, SIL.Motif.Host.Parser.WordOutcome.Skipped, "invalid")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 4, "motife", 0,
                            false, false, true, [], [])
                    }], 1000, seeded.FwDataPath, [])
                    { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate) with
            {
                GrammarWarnings = "warning: dropped allomorph\nwarning: missing boundary marker",
            },
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb", "motifc", "motifd", "motife"], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.Equal(["warning: dropped allomorph", "warning: missing boundary marker"], response.GrammarWarnings);
        var morphology = response.Words[0].Morphology!;
        Assert.Equal(2, morphology.Analyses.Count);
        Assert.Equal(2, morphology.Analyses[0].Morphs.Count);
        Assert.Equal(
            ["11111111-1111-1111-1111-111111111111", "33333333-3333-3333-3333-333333333333",
                "66666666-6666-6666-6666-666666666666"],
            morphology.Analyses.SelectMany(analysis => analysis.Morphs)
                .Select(morph => morph.Form));
        Assert.Equal("guess-a", morphology.Analyses[0].Morphs[0].GuessedString);
        Assert.True(response.Words[1].IsIncomplete);
        Assert.Single(response.Words[1].Morphology!.Analyses);
        Assert.Equal("source identity unavailable", response.Words[2].Morphology!.Unavailable.Single());
        Assert.Equal("analysed", response.Words[2].Outcome);
        Assert.Equal("Morphology evidence unavailable.", response.Words[3].EvidenceStatus);
        Assert.Equal("Morphology evidence unavailable: invalid shape.", response.Words[4].EvidenceStatus);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AssessmentCapturesEveryMatchedOpinionAndNumericQueriesUseIt(bool undecided, bool incomplete)
    {
        using var seeded = NewSeededScratch();
        ApprovedMorphology disapprovedMorphology;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(word => word.Form.VernacularDefaultWritingSystem.Text == SeededProject.AnalysedWordForm);
            var source = wordform.HumanApprovedAnalyses.Single();
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                if (undecided) cache.LangProject.DefaultUserAgent.SetEvaluation(source, Opinions.noopinion);
                var disapproved = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(disapproved);
                foreach (var original in undecided ? source.MorphBundlesOS.Take(1) : source.MorphBundlesOS)
                {
                    var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                    disapproved.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = original.MorphRA;
                    bundle.MsaRA = original.MsaRA;
                }
                cache.LangProject.DefaultUserAgent.SetEvaluation(disapproved, Opinions.disapproves);
            });
            disapprovedMorphology = Assert.Single(ApprovedMorphologyReader.ReadDisapproved(cache)[SeededProject.AnalysedWordForm]);
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var morphology = new ParseWordEvidence(SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0,
            SeededProject.AnalysedWordForm, 5, incomplete, false, false,
            [new ParseAnalysis(disapprovedMorphology.Morphs.Select(morph =>
                new ParseMorph(morph.Form, morph.Msa, morph.InflType, null)).ToArray())], []);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind == AssessmentKind.Coverage
            ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig")
                    { Morphology = morphology }], 1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
            : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var row = Assert.Single(outcome.Value!.Words);
        Assert.Equal(incomplete ? WordRowOutcome.Stopped : WordRowOutcome.Different, row.Comparison!.Outcome);
        Assert.Single(row.Comparison.RebuiltDisapproved);
        if (!incomplete && undecided) Assert.Equal("Your undecided analysis wasn't built", row.Comparison.Detail);
        if (!undecided) Assert.Equal(2, Assert.Single(row.Comparison.Readings).Matches.Count);
        var parse = outcome.Value.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKinds.Coverage);
        var stored = Assert.Single(parse.Words!);
        Assert.NotNull(stored.AnalysisComparison);
        Assert.Equal(ProjectionJson.Serialize(row.AnalysisComparison), ProjectionJson.Serialize(stored.AnalysisComparison));
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [], [SeededProject.AnalysedWordForm])).Succeeded);
        var current = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.True(current.Succeeded, current.Refusal?.Message);
        Assert.Equal(ProjectionJson.Serialize(row.Comparison), ProjectionJson.Serialize(Assert.Single(current.Value!.Assessment!.Words).Comparison));
        var overview = OverviewCommand.Overview(new OverviewRequest(seeded.FwDataPath));
        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.Equal(incomplete ? 0 : 1, overview.Value!.Accuracy.Violations);
        Assert.Equal(1, overview.Value.Accuracy.RejectedAnalysesRebuilt);
    }

    [Fact]
    public void AReadingMatchingACandidateIsGradedCandidate()
    {
        using var seeded = NewSeededScratch();
        string firstMorph, firstMsa;
        IReadOnlyList<ApprovedMorphology> approvedExpectations;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(w => w.Form.VernacularDefaultWritingSystem?.Text == SeededProject.AnalysedWordForm);
            var approved = wordform.HumanApprovedAnalyses.Single();
            firstMorph = approved.MorphBundlesOS[0].MorphRA!.Guid.ToString("D");
            firstMsa = approved.MorphBundlesOS[0].MsaRA!.Guid.ToString("D");

            // A second analysis nobody has approved or rejected: a candidate.
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var candidate = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(candidate);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                candidate.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = approved.MorphBundlesOS[0].MorphRA;
                bundle.MsaRA = approved.MorphBundlesOS[0].MsaRA;
            });
            new FwDataProjectLoader().SavePrivate(cache);
            approvedExpectations = ApprovedMorphologyReader.Read(cache)[SeededProject.AnalysedWordForm];
            Assert.Single(ApprovedMorphologyReader.ReadCandidates(cache)[SeededProject.AnalysedWordForm]);
        }

        var morphology = new ParseWordEvidence(
            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, SeededProject.AnalysedWordForm, 5, false, false, false,
            [new ParseAnalysis([new ParseMorph(firstMorph, firstMsa, null, null)])], []);
        var correctness = SIL.Motif.Host.Parser.MorphologyCorrectness.Compare(morphology, approvedExpectations);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig")
                        { Morphology = morphology, Correctness = correctness }],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var word = Assert.Single(outcome.Value!.Words);
        Assert.Equal(["candidate"], word.ReadingGrades);
        // The word still stands as approved: an approval outranks a candidate.
        Assert.Equal(ProjectStanding.Approved, word.ProjectStanding);
    }

    [Fact]
    public void ReadingsAreGradedAndMissedApprovedListsWhatTheParserDidNotProduce()
    {
        using var seeded = NewSeededScratch();
        string firstMorph, firstMsa, secondMorph, secondMsa;
        var expectedAnalysisId = string.Empty;
        IReadOnlyList<ApprovedMorphology> approvedExpectations;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(w => w.Form.VernacularDefaultWritingSystem?.Text == SeededProject.AnalysedWordForm);
            var approved = wordform.HumanApprovedAnalyses.Single();
            expectedAnalysisId = CanonicalId.FromGuid(approved.Guid).Value;
            firstMorph = approved.MorphBundlesOS[0].MorphRA!.Guid.ToString("D");
            firstMsa = approved.MorphBundlesOS[0].MsaRA!.Guid.ToString("D");
            secondMorph = approved.MorphBundlesOS[1].MorphRA!.Guid.ToString("D");
            secondMsa = approved.MorphBundlesOS[1].MsaRA!.Guid.ToString("D");

            // A second analysis on the same wordform, explicitly disapproved rather than left with no opinion.
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var disapproved = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(disapproved);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                disapproved.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = approved.MorphBundlesOS[0].MorphRA;
                bundle.MsaRA = approved.MorphBundlesOS[0].MsaRA;
                cache.LangProject.DefaultUserAgent.SetEvaluation(disapproved, Opinions.disapproves);
            });
            new FwDataProjectLoader().SavePrivate(cache);
            approvedExpectations = ApprovedMorphologyReader.Read(cache)[SeededProject.AnalysedWordForm];
        }

        var morphology = new ParseWordEvidence(
            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, SeededProject.AnalysedWordForm, 5, false, false, false,
            [
                new ParseAnalysis([new ParseMorph(firstMorph, firstMsa, null, null)]),
                new ParseAnalysis([new ParseMorph(
                    "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", null, null)]),
            ], []);
        var correctness = SIL.Motif.Host.Parser.MorphologyCorrectness.Compare(morphology, approvedExpectations);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig")
                        { Morphology = morphology, Correctness = correctness }],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var word = Assert.Single(outcome.Value!.Words);
        Assert.Equal(["disapproved", "no-opinion"], word.ReadingGrades);
        Assert.Equal(ProjectStanding.Approved, word.ProjectStanding);
        var missed = Assert.Single(word.MissedApproved!);
        Assert.NotNull(word.FixFirst);
        Assert.Equal(2, missed.Morphs.Count);
        Assert.Equal(SeededProject.FirstForm, missed.Morphs[0].Form);
        Assert.Equal(SeededProject.FirstGloss, missed.Morphs[0].Gloss);
        Assert.Equal(SeededProject.SecondForm, missed.Morphs[1].Form);
        Assert.Equal(SeededProject.SecondGloss, missed.Morphs[1].Gloss);
        Assert.Equal(expectedAnalysisId, missed.StoredAnalysisId);
        Assert.Equal(expectedAnalysisId, word.ExpectedAnalysis!.StoredAnalysisId);
        Assert.Equal("approved", word.ExpectedAnalysis.StoredAnalysisOpinion);
    }

    [Fact]
    public void ExpectedAnalysisUsesTheUniqueStoredCandidateWhenNoAnalysisIsApproved()
    {
        using var seeded = NewSeededScratch();
        var expectedAnalysisId = string.Empty;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(seeded.FwDataPath))
        {
            var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances();
            var wordform = wordforms.Single(item =>
                item.Form.VernacularDefaultWritingSystem?.Text == SeededProject.UnanalysedWordForm);
            var source = wordforms.Single(item =>
                item.Form.VernacularDefaultWritingSystem?.Text == SeededProject.AnalysedWordForm)
                .HumanApprovedAnalyses.Single();
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var candidate = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(candidate);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                candidate.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = source.MorphBundlesOS[0].MorphRA;
                bundle.MsaRA = source.MorphBundlesOS[0].MsaRA;
                expectedAnalysisId = CanonicalId.FromGuid(candidate.Guid).Value;
            });
            new FwDataProjectLoader().SavePrivate(cache);
        }

        var morphology = new ParseWordEvidence(
            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, SeededProject.UnanalysedWordForm, 5,
            false, false, false, [], []);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.Coverage
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.UnanalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "sig")
                        { Morphology = morphology }],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
                new SelectionRequest(false, [], [SeededProject.UnanalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var expected = Assert.Single(outcome.Value!.Words).ExpectedAnalysis;
        Assert.Equal(expectedAnalysisId, expected!.StoredAnalysisId);
        Assert.Equal("candidate", expected.StoredAnalysisOpinion);
    }

    [Fact]
    public void SecondRunReusesTheExistingBaselineRatherThanRecapturing()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();

        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded);
        Assert.False(first.Value!.Baseline.ReusedExistingBytes);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(second.Succeeded);
        Assert.True(second.Value!.Baseline.ReusedExistingBytes);
    }

    // A fresh store records no Apply, so only the project's save time shows the Baseline is old.
    [Fact]
    public void ARunAfterTheProjectWasSavedAgainMeasuresTheSavedProjectNotTheOlderBaseline()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        ReplaceProjectWithExtraEntry(seeded.FwDataPath, _template.OneExtraEntrySourceDir, _template.FwDataFileName,
            first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.False(second.Value!.Baseline.ReusedExistingBytes);
        Assert.NotEqual(first.Value.Baseline.Token, second.Value.Baseline.Token);
        Assert.Equal(new DateTimeOffset(File.GetLastWriteTimeUtc(seeded.FwDataPath), TimeSpan.Zero),
            second.Value.Baseline.SourceLastWriteUtc);
    }

    // A restored backup can keep an older save time yet differ from the Baseline.
    [Fact]
    public void ARunAfterAnOlderSavedFileWasRestoredMeasuresTheRestoredProject()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        ReplaceProjectWithExtraEntry(seeded.FwDataPath, _template.OneExtraEntrySourceDir, _template.FwDataFileName,
            first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(-5).UtcDateTime);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.False(second.Value!.Baseline.ReusedExistingBytes);
        Assert.NotEqual(first.Value.Baseline.Token, second.Value.Baseline.Token);
    }

    [Fact]
    public void ALaterSaveTimeWithTheSameContentAdvancesTheBaselineSaveTimeAndIsNotRecapturedAgain()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var touched = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        var after = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(touched.Succeeded, touched.Refusal?.Message);
        Assert.Equal(first.Value.Baseline.Token.SemanticIdentity, touched.Value!.Baseline.Token.SemanticIdentity);
        Assert.Equal(new DateTimeOffset(File.GetLastWriteTimeUtc(seeded.FwDataPath), TimeSpan.Zero),
            touched.Value.Baseline.SourceLastWriteUtc);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.True(after.Value!.Baseline.ReusedExistingBytes);
        Assert.Equal(touched.Value.Baseline.SourceLastWriteUtc, after.Value.Baseline.SourceLastWriteUtc);
    }

    [Fact]
    public void ACaptureRefusalOnAnIncompleteSavedFileIsPassedThrough()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var whole = File.ReadAllText(seeded.FwDataPath);
        File.WriteAllText(seeded.FwDataPath, whole[..(whole.Length / 2)]);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.False(second.Succeeded);
        Assert.Equal("baseline.source-incomplete", second.Refusal!.Code);
    }

    [Fact]
    public void ExplicitReparseRecordsItsRootAndRejectsWordsOutsideIt()
    {
        using var seeded = NewSeededScratch();
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath,
            "Default", [seeded.Seeded.TextId], [])).Succeeded);
        var managedRoot = NewManagedRoot();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, rawForScope: (scope, _, kind) =>
            kind == AssessmentKind.Coverage ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                ((AssessmentScope.Words)scope).WordForms.Select((word, index) => new SIL.Motif.Host.Parser.WordAnalysis(index, word, 1,
                    SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")).ToArray(), 1000, seeded.FwDataPath, []))
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var initial = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), managedRoot,
            assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var rootId = initial.Value!.Measurements.Single(item => item.Kind == AssessmentKinds.Coverage).AssessmentId;

        var rerun = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null),
            ReplaceAssessmentId: rootId), managedRoot, assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(rerun.Succeeded, rerun.Refusal?.Message);
        var rerunId = rerun.Value!.Measurements.Single(item => item.Kind == AssessmentKinds.Coverage).AssessmentId;
        Assert.Equal(rootId, OpenRepository(seeded.FwDataPath).Get(rerunId).ReplacesAssessmentId);
        var reopened = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
        Assert.Equal(rerunId, reopened.Value!.EffectiveWords.Single(word =>
            word.Word == SeededProject.AnalysedWordForm).Origin!.AssessmentId);
        Assert.Equal(rootId, reopened.Value.EffectiveWords.Single(word =>
            word.Word == SeededProject.UnanalysedWordForm).Origin!.AssessmentId);
        Assert.All(reopened.Value.Assessment!.Words, word => Assert.NotNull(word.OccurrenceCount));

        var outside = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["outside-the-original-run"], false, null),
            ReplaceAssessmentId: rootId), managedRoot, assessor, NewInvoker(), null, CancellationToken.None);
        Assert.False(outside.Succeeded);
        Assert.Equal("assess.invalid-replacement", outside.Refusal!.Code);
    }

    private FakeAssessor NewNoAnalysisAssessor(string fwDataPath) =>
        new("fake-assessor", CollectedKinds, rawForScope: (scope, _, kind) =>
            kind == AssessmentKind.Coverage ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                ((AssessmentScope.Words)scope).WordForms.Select((word, index) => new SIL.Motif.Host.Parser.WordAnalysis(index, word, 1,
                    SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")).ToArray(), 1000, fwDataPath, []))
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

    [Fact]
    public void ADefaultSelectionThatExcludesTextsMeasuresTheOthersAndNamesTheExcludedOnes()
    {
        using var seeded = NewSeededScratch();
        var other = Guid.NewGuid();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [other] });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        Assert.Equal([other], saved.Value!.Selection!.ExcludedTextIds);
        Assert.Empty(saved.Value.Selection.TextIds);
        var shown = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(seeded.FwDataPath));
        Assert.Equal([other], shown.Value!.Selection!.ExcludedTextIds);

        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, rawForScope: (scope, _, kind) =>
            kind == AssessmentKind.Coverage ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                ((AssessmentScope.Words)scope).WordForms.Select((word, index) => new SIL.Motif.Host.Parser.WordAnalysis(index, word, 1,
                    SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")).ToArray(), 1000, seeded.FwDataPath, []))
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var run = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(run.Succeeded, run.Refusal?.Message);
        var words = run.Value!.Measurements.Single(item => item.Kind == AssessmentKinds.Coverage);
        Assert.Contains(other.ToString("D"), run.Value!.Population!.Source, StringComparison.Ordinal);
        Assert.Contains("excluding 1 Text", run.Value.Population!.Source, StringComparison.Ordinal);
        var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.True(evidence.Succeeded, evidence.Refusal?.Message);
        Assert.Equal([seeded.Seeded.TextId], evidence.Value!.Selection!.ChosenTextIds);
        Assert.True(evidence.Value.Selection.TextCount > 0);
        Assert.NotNull(words);
    }

    [Fact]
    public void ExcludingTheOnlyTextLeavesNothingToMeasureAndExclusionBeatsInclusion()
    {
        using var seeded = NewSeededScratch();
        var textId = seeded.Seeded.TextId;
        var baseline = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(true, [], [], false, null)), NewManagedRoot(), NewNoAnalysisAssessor(seeded.FwDataPath),
            NewInvoker(), null, CancellationToken.None);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);

        var onlyExcluded = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [textId] });
        Assert.True(onlyExcluded.Succeeded, onlyExcluded.Refusal?.Message);
        var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.Equal("selection.empty", evidence.Refusal?.Code);

        var both = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Both", [textId], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [textId] });
        Assert.False(both.Succeeded);
        Assert.Equal("selection.empty", both.Refusal!.Code);

        var cleared = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [textId], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), onlyExcluded.Value!.Selection!.Revision) { ExcludedTextIds = [] });
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Empty(cleared.Value!.Selection!.ExcludedTextIds);
    }

    [Fact]
    public void ExcludingAGuidThatIsNotATextIsRefusedAndNamesTextsList()
    {
        using var seeded = NewSeededScratch();
        var assessor = NewNoAnalysisAssessor(seeded.FwDataPath);
        var baseline = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(true, [], [], false, null)), NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var notText = Guid.NewGuid();

        var refused = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [notText] });

        Assert.False(refused.Succeeded);
        Assert.Equal("selection.excluded-not-text", refused.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, refused.Refusal.Reason);
        Assert.Contains(notText.ToString("D"), refused.Refusal.Message, StringComparison.Ordinal);
        var next = SIL.Motif.Contract.Commands.RefusalCatalog.Specs[refused.Refusal.Code].StepFor(refused.Refusal.Facts);
        Assert.Equal("texts list", next!.Command);
    }

    [Fact]
    public void CancellationWhileTheAssessorIsRunningRecordsNoAssessments()
    {
        using var seeded = NewSeededScratch();
        var cancellingAssessor = new FakeAssessor(
            "cancelling", CollectedKinds, _ => throw new OperationCanceledException());

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), cancellingAssessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assessment.cancelled", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal.Reason);

        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Fact]
    public void CancellingDefaultSelectionAtCompletionDoesNotRetainTheInvocation()
    {
        using var seeded = NewSeededScratch();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [], [SeededProject.AnalysedWordForm], 1000, ParserWorkLimit.Default));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        using var cancellation = new CancellationTokenSource();
        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, null), NewManagedRoot(), NewAssessor(), NewInvoker(),
            progress =>
            {
                if (progress.Stage == AssessmentStage.Complete) cancellation.Cancel();
            }, cancellation.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assessment.cancelled", outcome.Refusal!.Code);
        using var database = OpenDatabase(seeded.FwDataPath);
        var project = new ProjectLocator(
            Path.GetFullPath(seeded.FwDataPath), Path.GetFileNameWithoutExtension(seeded.FwDataPath));
        Assert.Empty(new RetainedInvocationRepository(database).List(ProjectWorkspaceKey.Compute(project)));
        Assert.Empty(new AssessmentRepository(database).ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Fact]
    public void AnEmptySelectionIsRefusedAndRecordsNoAssessments()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var noSources = new SelectionRequest(false, [], [], false, null);

        var outcome = AssessCommand.Run(
            new AssessRequest(fwDataPath, noSources), NewManagedRoot(), NewAssessor(), NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.empty", outcome.Refusal!.Code);

        var repository = OpenRepository(fwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Fact]
    public void ProgressReportsCommandStagesWhenTheAssessorDoesNotStreamWords()
    {
        using var seeded = NewSeededScratch();
        var stages = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), NewAssessor(), NewInvoker(),
            stages.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(
            new[]
            {
                AssessmentStage.Capturing,
                AssessmentStage.SelectingWords,
                AssessmentStage.Parsing,
                AssessmentStage.Finalizing,
                AssessmentStage.Complete,
            },
            stages.Select(stage => stage.Stage));
        var parsing = Assert.Single(stages, stage => stage.Stage == AssessmentStage.Parsing);
        Assert.Equal(2, parsing.Total);
    }

    [Fact]
    public void FinalizingProgressCountsWordsBetweenParsingAndComplete()
    {
        using var seeded = NewSeededScratch();
        var stages = new List<AssessmentProgress>();

        var outcome = AssessTwoWords(seeded, stages.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var finalizing = stages.Where(stage => stage.Stage == AssessmentStage.Finalizing).ToArray();
        Assert.NotEmpty(finalizing);
        Assert.All(finalizing, stage => Assert.Equal(2, stage.Total));
        Assert.Equal(0, finalizing[0].Completed);
        Assert.Equal(2, finalizing[^1].Completed);
        Assert.Equal("Preparing results: 2 of 2 words", finalizing[^1].Message);
        Assert.Equal(finalizing.Select(stage => stage.Completed).Order(), finalizing.Select(stage => stage.Completed));
        var order = stages.Select(stage => stage.Stage).ToList();
        Assert.True(order.LastIndexOf(AssessmentStage.Finalizing) < order.IndexOf(AssessmentStage.Complete));
    }

    [Fact]
    public void CancellingDuringFinalizingReturnsCancelledAndStoresNothing()
    {
        using var seeded = NewSeededScratch();
        using var cancellation = new CancellationTokenSource();

        var outcome = AssessTwoWords(seeded, progress =>
        {
            if (progress.Stage == AssessmentStage.Finalizing && progress.Completed >= 1) cancellation.Cancel();
        }, cancellation.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assessment.cancelled", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal.Reason);
        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Fact]
    public void ARequestCollectWithAnUnknownNameIsRefused()
    {
        using var seeded = NewSeededScratch();

        var outcome = AssessTwoWords(seeded, null, CancellationToken.None, collect: ["Coverage", "Bogus"]);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.unsupported-kind", outcome.Refusal!.Code);
    }

    [Fact]
    public void AnEmptyRequestCollectIsRefusedRatherThanTreatedAsTheDefault()
    {
        using var seeded = NewSeededScratch();

        var outcome = AssessTwoWords(seeded, null, CancellationToken.None, collect: []);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.collect-empty", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, outcome.Refusal.Reason);
    }

    [Fact]
    public void ProgressForwardsTheAssessorWordAndLimitDetails()
    {
        using var seeded = NewSeededScratch();
        var stopped = new StoppedParseWord("motifa", "CAP", 54000);
        var slowest = new ParseWordTiming("motifa", 54000);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds)
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
            EmitProgress = publish => publish(new TrialWordProgress(1, 2, "motifb")
            {
                StoppedWords = [stopped],
                SlowestWord = slowest,
            }),
        };
        var stages = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms, PerWordLimitMs: 700), NewManagedRoot(), assessor,
            NewInvoker(), stages.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var forwarded = Assert.Single(stages, stage => stage.Stage == AssessmentStage.Parsing && stage.CurrentWord == "motifb");
        Assert.Equal(1, forwarded.Completed);
        Assert.Equal(2, forwarded.Total);
        Assert.Equal(700, forwarded.PerWordLimitMs);
        Assert.Equal([stopped], forwarded.StoppedWords);
        Assert.Equal(slowest, forwarded.SlowestWord);
    }

    [Fact]
    public void ProgressReportsParserCapacityWaitAndEndWithTheLatestWordCounts()
    {
        using var seeded = NewSeededScratch();
        var assessor = new LazyPanGlossAssessor(() => new AdmissionWaitAssessor(NewAssessor()));
        var progress = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath, AllWordforms,
                PerWordLimitMs: 700), NewManagedRoot(), assessor, NewInvoker(), progress.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var wait = Assert.Single(progress, item => item.Message == "Waiting for parser capacity.");
        var end = Assert.Single(progress, item => item.Message == "Parser capacity wait ended.");
        Assert.Equal(AssessmentStage.Parsing, wait.Stage);
        Assert.Equal((0, 2, null), (wait.Completed, wait.Total, wait.CurrentWord));
        Assert.Equal(700, wait.PerWordLimitMs);
        Assert.Equal(AssessmentStage.Parsing, end.Stage);
        Assert.Equal((wait.Completed, wait.Total, wait.CurrentWord),
            (end.Completed, end.Total, end.CurrentWord));
    }

    // The parser existing is not the parser working: a subcommand it lacks must refuse, not kill the app.
    [Fact]
    public void AParserThatFailsOnceRunningIsRefusedRatherThanEscapingAsAnException()
    {
        using var seeded = NewSeededScratch();
        var failingAssessor = new FakeAssessor(
            "unavailable-at-run", CollectedKinds,
            _ => throw new AssessorUnavailableException("unavailable-at-run", "pangloss assess exited 1"));

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(),
            failingAssessor, NewInvoker(), onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Contains("pangloss assess exited 1", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AParserStoppedForMemoryIsRefusedAsOutOfMemoryWithTheLimitPeakAndSetting()
    {
        using var seeded = NewSeededScratch();
        var kill = new SIL.Motif.Host.PanGloss.PanGlossMemoryKill(12UL << 30, 13UL << 30);
        var assessor = new FakeAssessor("memory-hungry", CollectedKinds,
            _ => throw new AssessorUnavailableException("memory-hungry", kill.Describe()) { MemoryKill = kill });

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), assessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        var refusal = outcome.Refusal!;
        Assert.Equal("assess.out-of-memory", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("12 GiB", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("13 GiB", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("MOTIF_PARSER_MEMORY_LIMIT", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(seeded.FwDataPath, refusal.Facts!["projectPath"]);
        Assert.Equal((12UL << 30).ToString(System.Globalization.CultureInfo.InvariantCulture), refusal.Facts["limitBytes"]);
        Assert.Equal((13UL << 30).ToString(System.Globalization.CultureInfo.InvariantCulture), refusal.Facts["peakBytes"]);
        Assert.Equal("MOTIF_PARSER_MEMORY_LIMIT", refusal.Facts["setting"]);
    }

    [Fact]
    public void AnOutOfMemoryDuringAssessIsRefusedAsAssessOutOfMemoryNamingTheWorkaround_AndRecordsNothing()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("memory-hungry", CollectedKinds,
            _ => throw new OutOfMemoryException("Insufficient memory to continue the execution of the program."));

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), assessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        var refusal = outcome.Refusal!;
        Assert.Equal("assess.out-of-memory", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("fewer words", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(seeded.FwDataPath, refusal.Facts!["projectPath"]);
        Assert.Empty(OpenRepository(seeded.FwDataPath).ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Fact]
    public void AnAssessorThatCouldNotRunItsParser_IsRefusedAsParserUnavailable_AndRecordsNothing()
    {
        using var seeded = NewSeededScratch();
        var unavailableAssessor = new FakeAssessor("fake-assessor", CollectedKinds,
            _ => throw new AssessorUnavailableException("fake-assessor", "no pangloss here"));

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), unavailableAssessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Contains("no pangloss here", outcome.Refusal.Message, StringComparison.Ordinal);

        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    // A mistyped path must report the missing project, not any collaborator this run would otherwise use.
    [Fact]
    public void AMissingProjectIsRefusedBeforeTheParserIsEvenBuilt()
    {
        var mustNotRun = new LazyPanGlossAssessor(
            () => throw new InvalidOperationException("A refused request must never build the Assessor."));
        var unreachableInvoker = new FakeInvoker
        {
            Respond = _ => throw new InvalidOperationException("A refused request must never reach the invoker."),
        };

        var outcome = AssessCommand.Run(
            new AssessRequest(Path.Combine(_managedRootsParent, "absent.fwdata"), AllWordforms), NewManagedRoot(),
            mustNotRun, unreachableInvoker, onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("project.not-found", outcome.Refusal!.Code);
    }

    [Fact]
    public void ParserDiscoveryFailureIsRefusedThroughTheLazyAssessor()
    {
        using var seeded = NewSeededScratch();
        var assessor = new LazyPanGlossAssessor(() =>
            throw new SIL.Motif.Host.Parser.ParserUnavailableException("parser absent"));
        var stages = new List<AssessmentStage>();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), assessor, NewInvoker(),
            progress => stages.Add(progress.Stage), CancellationToken.None);

        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Contains("parser absent", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AssessmentStage.Parsing, stages);
        Assert.Empty(OpenRepository(seeded.FwDataPath).ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind()));
    }

    [Fact]
    public void AnAssessmentWithNoParserRefusesBeforeReportingCaptureProgress()
    {
        using var seeded = NewSeededScratch();
        var stages = new List<AssessmentStage>();

        var outcome = AssessCommand.Assess(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(),
            parserPath: null, progress => stages.Add(progress.Stage), CancellationToken.None);

        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Empty(stages);
    }

    private static readonly IReadOnlyList<AssessmentKind> CollectedKinds =
        [AssessmentKind.Coverage];

    private FakeAssessor NewAssessor() => new("fake-assessor", CollectedKinds)
    {
        CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
            _managedRootsParent, scope, candidate),
    };

    [Theory]
    [InlineData(null, "assess")]
    [InlineData("trial before-assess", "trial before-assess")]
    public void ACommandWaitingBehindAnAssessIsToldItsPurposeAndProject(string? outer, string purpose)
    {
        using var seeded = NewSeededScratch();
        string? told = null;
        var assessor = new ProbingAssessor(NewAssessor(), async token =>
            told = await SlotHolderProbe.WaiterMessageAsync(token));
        using var label = outer is null ? null : PanGlossSlotWait.Begin(outer, seeded.FwDataPath);

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains($", {purpose}, project {Path.GetFullPath(seeded.FwDataPath)}, motif ", told,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ACommandWaitingBehindAnyStoreCommandsParserRunIsToldItsProject()
    {
        using var seeded = NewSeededScratch();
        string? told = null;

        var outcome = ProjectStoreCommand.Run(seeded.FwDataPath, "1.0.0", (_, _) =>
        {
            told = SlotHolderProbe.WaiterMessageAsync(CancellationToken.None).GetAwaiter().GetResult();
            return SIL.Motif.Contract.Commands.CommandOutcome<string>.Success("");
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains($", assess:batch, project {Path.GetFullPath(seeded.FwDataPath)}, motif ", told,
            StringComparison.Ordinal);
    }

    private sealed class ProbingAssessor(IAssessor inner, Func<CancellationToken, Task> probe) : IAssessor
    {
        public string Name => inner.Name;
        public IReadOnlyList<AssessmentKind> SupportedKinds => inner.SupportedKinds;

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, CancellationToken cancellationToken) =>
            inner.ProduceAsync(scope, exportedCandidate, cancellationToken);

        public async Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, Action<TrialWordProgress> onProgress, Action<bool>? onAdmissionWait,
            CancellationToken cancellationToken)
        {
            await probe(cancellationToken);
            return await inner.ProduceAsync(scope, exportedCandidate, onProgress, cancellationToken);
        }
    }

    private sealed class AdmissionWaitAssessor(IAssessor inner) : IAssessor
    {
        public string Name => inner.Name;
        public IReadOnlyList<AssessmentKind> SupportedKinds => inner.SupportedKinds;

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, CancellationToken cancellationToken) =>
            inner.ProduceAsync(scope, exportedCandidate, cancellationToken);

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, Action<TrialWordProgress> onProgress, CancellationToken cancellationToken) =>
            inner.ProduceAsync(scope, exportedCandidate, onProgress, cancellationToken);

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, Action<TrialWordProgress> onProgress, Action<bool>? onAdmissionWait,
            CancellationToken cancellationToken)
        {
            onAdmissionWait?.Invoke(true);
            try { return inner.ProduceAsync(scope, exportedCandidate, onProgress, cancellationToken); }
            finally { onAdmissionWait?.Invoke(false); }
        }
    }

    // Answers every PanGloss request with a fixed body; no test here asserts on its content.
    private static FakeInvoker NewInvoker() => new()
    {
        Respond = _ => new PanGlossOutcome.Completed("fake output", string.Empty, TimeSpan.Zero),
    };

    // Assesses the seeded Text's two words so the Uses tests have stored analyses.
    private SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse> AssessForUses(SeededScratch seeded)
    {
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], [])).Succeeded);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.Coverage => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 9, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none"),
                 new(1, SeededProject.UnanalysedWordForm, 15, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        return AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(), assessor,
            new FakeInvoker(), null, CancellationToken.None);
    }

    // Assesses the seeded Text's two words so Finalizing has two words to count.
    private SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse> AssessTwoWords(
        SeededScratch seeded, Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken,
        IReadOnlyList<string>? collect = null)
    {
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], [])).Succeeded);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.Coverage => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 9, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none"),
                 new(1, SeededProject.UnanalysedWordForm, 15, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        return AssessCommand.Run(new AssessRequest(seeded.FwDataPath, Collect: collect), NewManagedRoot(), assessor,
            new FakeInvoker(), onProgress, cancellationToken);
    }

    // Copies the class's pre-seeded project files; LcmCache opens only for tests that mutate it.
    private SeededScratch NewSeededScratch()
    {
        var projectDir = Path.Combine(_managedRootsParent, "proj-" + Guid.NewGuid().ToString("N"));
        PristineProjectFixture.CopyFieldWorksProjectFiles(_template.SourceDir, projectDir);
        return new SeededScratch(Path.Combine(projectDir, _template.FwDataFileName), _template.Seeded);
    }

    private sealed class SeededScratch(string fwDataPath, SeededText seeded) : IDisposable
    {
        private LcmCache? _cache;
        public string FwDataPath => fwDataPath;
        public SeededText Seeded => seeded;
        public LcmCache Cache => _cache ??= new FwDataProjectLoader().LoadScratchCopy(fwDataPath);

        public void Dispose()
        {
            _cache?.Dispose();
            _cache = null;
        }
    }

    internal static IAssessmentRepository OpenRepository(string fwDataPath)
    {
        var database = OpenDatabase(fwDataPath);
        return new AssessmentRepository(database);
    }

    private static MotifDatabase OpenDatabase(string fwDataPath)
    {
        var project = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        return MotifDatabase.OpenOwned(databasePath, project, MotifSchema.CurrentSchema, new Version(1, 0));
    }

    internal string NewManagedRoot()
    {
        var root = Path.Combine(_managedRootsParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
