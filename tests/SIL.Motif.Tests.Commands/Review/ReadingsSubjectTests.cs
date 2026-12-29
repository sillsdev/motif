using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class ReadingsSubjectTests(ReadingsSubjectTests.SharedReadingsFixture shared)
    : IClassFixture<ReadingsSubjectTests.SharedReadingsFixture>
{
    public sealed class SharedReadingsFixture : IDisposable
    {
        private enum ProjectState { Parity, Dirty }

        private readonly string _snapshotRoot = MachineScope.UniqueScratch("motif-readings-snapshots-");
        private readonly string _baseSnapshotDir;
        private readonly string _paritySnapshotDir;
        private readonly ReviewAcceptanceFixture _acceptance;
        private ProjectState _state;

        public SharedReadingsFixture()
        {
            try
            {
                _baseSnapshotDir = Path.Combine(_snapshotRoot, "base-snapshot");
                _paritySnapshotDir = Path.Combine(_snapshotRoot, "parity-snapshot");
                _acceptance = new ReviewAcceptanceFixture();
                SnapshotDirectoryAtomic(_acceptance.Root, _acceptance.Project, _baseSnapshotDir);
                TrialReadingDeltaTests.PublishParityTrial(_acceptance.Project);
                SnapshotDirectoryAtomic(_acceptance.Root, _acceptance.Project, _paritySnapshotDir);
                _state = ProjectState.Parity;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // Read-only parity tests share the live parity directory when it is clean.
        internal string ParityProject
        {
            get
            {
                if (_state != ProjectState.Parity)
                {
                    _ = RestoreDirectory(_paritySnapshotDir, _acceptance.Root);
                    _state = ProjectState.Parity;
                }
                return _acceptance.Project;
            }
        }

        internal string RestoreParityForMutation()
        {
            _state = ProjectState.Dirty;
            return RestoreDirectory(_paritySnapshotDir, _acceptance.Root);
        }

        internal string RestoreBaseForMutation()
        {
            _state = ProjectState.Dirty;
            return RestoreDirectory(_baseSnapshotDir, _acceptance.Root);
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
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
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

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataRel = Path.GetRelativePath(snapshotDir,
                Directory.GetFiles(snapshotDir, "*.fwdata", SearchOption.AllDirectories).Single());
            var workFwDataPath = Path.Combine(workDir, fwDataRel);
            var workStorePath = StorePathFor(workFwDataPath);
            QuiesceAllDatabases(workDir);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
            return workFwDataPath;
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
                    file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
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
            if (_acceptance is not null)
            {
                QuiesceAllDatabases(_acceptance.Root);
                try { _acceptance.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            QuiesceAllDatabases(_snapshotRoot);
            TryDeleteDirectory(_snapshotRoot);
        }
    }
    private static string Golden(string name)
    {
        using var stream = typeof(ReadingsSubjectTests).Assembly.GetManifestResourceStream("ReadingsParity." + name)!;
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        return reader.ReadToEnd();
    }

    private static SubjectQueryRequest Request(string project, string? where = null, string? group = null, string? @in = null, string? vs = "baseline",
        string? at = null, string? output = null, string? format = null, string? select = null) =>
        new(project, "readings", at ?? "trial:" + TrialReadingDeltaTests.ParityJob, where, select, group, Out: output, Format: format,
            In: @in ?? "trial:" + TrialReadingDeltaTests.ParityJob, Vs: vs);

    [Fact]
    public void RowsKeepTheShapesTheTrialDeltaRowsHad()
    {
        var project = shared.ParityProject;

        var outcome = SubjectQueryCommand.Run(Request(project, where: "side is retired"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var row = outcome.Value!["rows"]!.AsArray().Single(item => item!["word"]!.ToString().Equals("lost", StringComparison.OrdinalIgnoreCase))!.AsObject();
        Assert.Equal("retired", row["side"]!.ToString());
        Assert.Equal(1, long.Parse(row["count"]!.ToString()));
        var morph = row["signature"]!.AsArray().Single()!.AsObject();
        Assert.NotNull(morph["entryId"]);
        Assert.Contains("lost", row["change"]!.AsArray().Select(item => item!.ToString()));
    }

    [Fact]
    public void TheGuideColumnReadsTheTrialsFrozenCopyAndFiltersByASection()
    {
        var project = shared.ParityProject;
        var job = TrialReadingDeltaTests.ParityJob;
        var scratch = SIL.Motif.Worker.Jobs.TrialScratchPath.ForJob(job);
        try
        {
            var entryId = SubjectQueryCommand.Run(Request(project, select: "word,morph"), TestActors.Person).Value!["rows"]!.AsArray()
                .Select(row => row!["morph"]!.AsArray().FirstOrDefault()?.ToString()).First(id => !string.IsNullOrEmpty(id))!;
            Directory.CreateDirectory(scratch);
            var copy = Path.Combine(scratch, "copy.fwdata");
            File.Copy(project, copy);
            using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadCache(copy))
            {
                SeededGdrs.Seed(cache);
                SeededGdrs.SeedLinkedRecord(cache, "GDR-R", SIL.Motif.Contract.Ids.CanonicalId.Parse(entryId).ToGuid());
                new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);
            }

            var outcome = SubjectQueryCommand.Run(Request(project, where: "guide is GDR-R", select: "word,morph,guide"), TestActors.Person);

            Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
            var rows = outcome.Value!["rows"]!.AsArray();
            Assert.NotEmpty(rows);
            Assert.All(rows, row =>
            {
                Assert.Contains(entryId, row!["morph"]!.AsArray().Select(item => item!.ToString()));
                Assert.Equal("GDR-R", row["guide"]!.AsArray().Single()!["name"]!.ToString());
            });
            Assert.Equal(RefusalCodes.GdrNotFound, SubjectQueryCommand.Run(Request(project, where: "guide is GDR-404"), TestActors.Person).Refusal!.Code);
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    [Fact]
    public void GroupingReadingsByGuideIsRefusedBecauseASectionListIsManyValued()
    {
        var project = shared.ParityProject;

        var outcome = SubjectQueryCommand.Run(Request(project, group: "guide"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal("group", outcome.Refusal!.Facts["argument"]);
    }

    [Fact]
    public void TheGuideColumnOfATrialWithNoFrozenCopyIsRefusedNotEmpty()
    {
        var project = shared.ParityProject;

        var outcome = SubjectQueryCommand.Run(Request(project, select: "word,guide"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryStateUnavailable, outcome.Refusal!.Code);
    }

    private static IEnumerable<string[]> GoldenEntries(string name) => Golden(name).Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonNode.Parse(line)!["signature"]!.AsArray().Select(morph => morph!["entryId"]!.ToString()).ToArray());

    [Theory]
    [InlineData("retired", "expect-retired.jsonl")]
    [InlineData("added", "expect-added.jsonl")]
    public void GroupBySignatureAndMorphCountTheRowsTheManifestsHold(string side, string golden)
    {
        var project = shared.ParityProject;
        var rows = GoldenEntries(golden).ToArray();

        var bySignature = SubjectQueryCommand.Run(Request(project, where: $"bucket is {side}", group: "signature"), TestActors.Person).Value!["groups"]!.AsArray()
            .ToDictionary(group => group!["signature"]!.ToString(), group => group!["count"]!.GetValue<int>());
        var byMorph = SubjectQueryCommand.Run(Request(project, where: $"bucket is {side}", group: "morph"), TestActors.Person).Value!["groups"]!.AsArray()
            .ToDictionary(group => group!["morph"]!.ToString(), group => group!["count"]!.GetValue<int>());

        Assert.Equal(rows.GroupBy(entries => string.Join(" + ", entries)).ToDictionary(group => group.Key, group => group.Count()), bySignature);
        Assert.Equal(rows.SelectMany(entries => entries.Distinct()).GroupBy(entry => entry).ToDictionary(group => group.Key, group => group.Count()), byMorph);
    }

    static void AssertSameSensesExceptCreatedAliases(JsonNode? fromFile, JsonNode? fromRow)
    {
        if (fromFile is JsonValue value && value.TryGetValue<string>(out var text) && text.StartsWith("created:", StringComparison.Ordinal)) return;
        if (fromFile is JsonArray fileArray)
        {
            var rowArray = Assert.IsType<JsonArray>(fromRow);
            Assert.Equal(fileArray.Count, rowArray.Count);
            for (var index = 0; index < fileArray.Count; index++) AssertSameSensesExceptCreatedAliases(fileArray[index], rowArray[index]);
        }
        else if (fromFile is JsonObject fileObject)
        {
            var rowObject = Assert.IsType<JsonObject>(fromRow);
            Assert.Equal(fileObject.Count, rowObject.Count);
            foreach (var (key, child) in fileObject) AssertSameSensesExceptCreatedAliases(child, rowObject[key]);
        }
        else Assert.Equal(fromFile?.ToJsonString(), fromRow?.ToJsonString());
    }

    [Fact]
    public void AMovedBaselineRefusesVsBaseline()
    {
        var project = shared.RestoreParityForMutation();
        TrialReadingDeltaTests.MoveBaseline(project);

        var outcome = SubjectQueryCommand.Run(Request(project), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryTrialBaselineMoved, outcome.Refusal!.Code);
        Assert.True(SubjectQueryCommand.Run(Request(project, vs: null), TestActors.Person).Succeeded);
    }

    [Theory]
    [InlineData("side is removed", "side", "retired", "added")]
    [InlineData("side in retired,removed", "side", "retired", "added")]
    [InlineData("side not removed", "side", "retired", "added")]
    [InlineData("side is RETIRED", "side", "retired", "added")]
    [InlineData("bucket is removed", "bucket", "retired", "added")]
    public void InvalidFixedColumnValuesAreRefusedWithTheAllowedList(string where, string column, string first, string second)
    {
        var plan = SubjectEngine.Plan(ReadSubjects.Readings, new SubjectQuery("readings", Where: where));
        Assert.False(plan.Succeeded);
        Assert.Equal(RefusalCodes.QueryInvalid, plan.Refusal!.Code);
        Assert.Contains(column, plan.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(first, plan.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(second, plan.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(first, plan.Refusal.Facts["allowed"], StringComparison.Ordinal);
        Assert.Contains(second, plan.Refusal.Facts["allowed"], StringComparison.Ordinal);
    }

    [Fact]
    public void ValidFoldedRegexAndExistsPredicatesOnFixedColumnsAreAccepted()
    {
        Assert.True(SubjectEngine.Plan(ReadSubjects.Readings, new SubjectQuery("readings", Where: "side is retired")).Succeeded);
        Assert.True(SubjectEngine.Plan(ReadSubjects.Readings, new SubjectQuery("readings", Where: "side is RETIRED", FoldCase: true)).Succeeded);
        Assert.True(SubjectEngine.Plan(ReadSubjects.Readings, new SubjectQuery("readings", Where: "side ~ \"ret.*\"")).Succeeded);
        Assert.True(SubjectEngine.Plan(ReadSubjects.Readings, new SubjectQuery("readings", Where: "side exists")).Succeeded);

        var words = SubjectEngine.CheckValues(ReadSubjects.Words,
            QueryExprText.TryParse("parse.state is bogus", out var expr, out _) ? expr : null);
        Assert.NotNull(words);
        Assert.Equal(RefusalCodes.QueryInvalid, words!.Code);
        Assert.Contains("parsed", words.Message, StringComparison.Ordinal);

        Assert.Null(SubjectEngine.CheckValues(ReadSubjects.Words,
            QueryExprText.TryParse("parse.state is unparsed", out var unparsed, out _) ? unparsed : null));
        Assert.Null(SubjectEngine.CheckValues(ReadSubjects.Words,
            QueryExprText.TryParse("parse.state is approved", out var approved, out _) ? approved : null));
        Assert.True(SubjectEngine.Plan(ReadSubjects.Msas, new SubjectQuery("msas", Where: "kind is MoUnclassifiedAffixMsa")).Succeeded);
        Assert.True(SubjectEngine.Plan(ReadSubjects.Msas, new SubjectQuery("msas", Where: "kind is MoDerivStepMsa")).Succeeded);
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = MachineScope.UniqueScratch("motif-readings-");
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    [Fact]
    public void ATrialWhoseJobWasEvictedRefusesWithWhyAndHowToRunItAgain()
    {
        var project = shared.ParityProject;

        var outcome = SubjectQueryCommand.Run(Request(project, @in: "trial:job/evicted", at: "trial:job/evicted"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.TrialExportUnavailable, outcome.Refusal!.Code);
        Assert.Contains("has no job in this project's store", outcome.Refusal.Message);
        Assert.Contains("evicted", outcome.Refusal.Message);
        Assert.Contains("run the Trial again (motif trial --project", outcome.Refusal.Message);
        Assert.Equal("absent", outcome.Refusal.Facts["jobStatus"]);
    }

    [Fact]
    public void ACompletedTrialWhoseExportWasSweptSaysSoAndNamesTheRerun()
    {
        var project = shared.RestoreParityForMutation();
        var removed = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM ReviewReports WHERE TrialJobId IS NOT NULL;";
            Assert.True(command.ExecuteNonQuery() > 0);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var outcome = SubjectQueryCommand.Run(Request(project), TestActors.Person);

        Assert.Equal(RefusalCodes.TrialExportUnavailable, outcome.Refusal!.Code);
        Assert.Contains("completed at", outcome.Refusal.Message);
        Assert.Contains("no longer retained", outcome.Refusal.Message);
        Assert.Equal("Completed", outcome.Refusal.Facts["jobStatus"]);
    }

    [Fact]
    public void QueryReadingsAcrossMultipleWordChunksKeepsExactCountsAndOnlyChangedRows()
    {
        using var fixture = new SqliteProjectFixture();
        var forms = Enumerable.Range(0, 1200)
            .Select(i => TrialReadingDeltaTests.Form($"unchanged-{i:D4}", [1], [1]))
            .Concat(Enumerable.Range(0, 5)
                .Select(i => TrialReadingDeltaTests.Form($"changed-{i:D4}", [1], [2])))
            .ToArray();
        var jobId = "job/chunked-readings";
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.AddTrial(database, located, forms, jobId: jobId);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);
        using var directory = new TempDirectory();
        var outFile = Path.Combine(directory.Path, "readings.jsonl");

        var outcome = SubjectQueryCommand.Run(
            Request(fixture.Project, @in: "trial:" + jobId, at: "trial:" + jobId,
                select: "word,side,bucket,change", output: outFile, format: "jsonl"),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1205, (long)outcome.Value!["counts"]!["measured"]!);
        Assert.Equal(1205, (long)outcome.Value!["counts"]!["parsedBefore"]!);
        Assert.Equal(5, (long)outcome.Value!["counts"]!["changed"]!);
        var lines = File.ReadAllLines(outFile);
        Assert.Equal(10, lines.Length);
        var words = lines.Select(line => JsonNode.Parse(line)!["word"]!.GetValue<string>()).Distinct().Order().ToArray();
        Assert.Equal(Enumerable.Range(0, 5).Select(i => $"changed-{i:D4}").ToArray(), words);
    }
}
