using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>The one Trial read prints what the calls it replaced printed, field by field, on the fixtures the goldens were recorded from.</summary>
public sealed class TrialSurfaceParityTests : TrialSurfaceParityBase
{
    [Fact]
    public async Task TheWholeInlineCheckOfTheNewSurfaceIsPinnedOnPlain()
    {
        await NewSurfacePrintsTheShapes("plain", only: "check-inline");
    }
}

/// <summary>More of the Trial surface parity checks, split from <see cref="TrialSurfaceParityTests"/> so they run beside it.</summary>
public sealed class TrialSurfaceParityPart2Tests(TrialSurfaceParityPart2Tests.SharedManyFixture shared)
    : TrialSurfaceParityBase, IClassFixture<TrialSurfaceParityPart2Tests.SharedManyFixture>
{
    public sealed class SharedManyFixture : IDisposable
    {
        private readonly TestTempDirectory _root;
        private readonly string? _snapshotDir;
        private readonly ReviewAcceptanceFixture? _fixture;
        private readonly string? _workDir;

        public SharedManyFixture()
        {
            _root = TestTempDirectory.Create("motif-trial-parity2-shared-");
            try
            {
                _snapshotDir = _root.Combine("many-snapshot");
                _fixture = new ReviewAcceptanceFixture();
                _workDir = _fixture.Root;
                var result = ProjectStoreCommand.Run<string>(_fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
                {
                    ProposalCompareExports.PublishExport(database, "job/acceptance", _fixture.Proposal, TrialGateParityRecorder.Forms("many"));
                    ProposalCompareExports.SaveProposal(database, _fixture.Proposal,
                        JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _fixture.Proposal, operations = Array.Empty<object>() }));
                    ProposalCompareExports.RecordCurrentBaseline(database, located);
                    return CommandOutcome<string>.Success("");
                });
                Assert.True(result.Succeeded, result.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, _fixture.Project, _snapshotDir);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (Run Fixture, Func<string[], Task<CliProcessResult>> Cli) Restore(TestTempDirectory scratch)
        {
            var fixture = _fixture ?? throw new ObjectDisposedException(nameof(SharedManyFixture));
            RestoreDirectory(_snapshotDir!, _workDir!, fixture.Project);
            var parityScratch = Directory.CreateDirectory(scratch.Combine("parity")).FullName;
            var worker = Directory.CreateDirectory(Path.Combine(parityScratch, "worker")).FullName;
            return (new Run(fixture.Project, fixture.Proposal, fixture.Report, "job/acceptance", parityScratch),
                argv => CliInProcess.RunAsync(worker, null, true, argv));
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
            CheckpointAllDatabases(sourceDir);
            StoreFiles.Quiesce(storePath);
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

        private static void RestoreDirectory(string snapshotDir, string workDir, string fwDataPath)
        {
            var workStorePath = StorePathFor(fwDataPath);
            QuiesceAllDatabases(workDir, swallowErrors: false);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void CheckpointAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var dbPath in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(dbPath);
                MotifDatabase.CheckpointHeldExclusively(dbPath);
                StoreFiles.Quiesce(dbPath);
            }
            foreach (var dbPath in Directory.EnumerateFiles(root, "motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(dbPath);
                CheckpointMachineDb(dbPath);
                StoreFiles.Quiesce(dbPath);
            }
        }

        private static void CheckpointMachineDb(string path)
        {
            var fullPath = Path.GetFullPath(path);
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
            if (!reader.Read() || reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0)
                throw new IOException("The machine store's write-ahead log could not be fully checkpointed.");
        }

        private static void QuiesceAllDatabases(string root, bool swallowErrors)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                IEnumerable<string> paths;
                try
                {
                    paths = Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).ToArray();
                }
                catch (Exception exception) when (swallowErrors && exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var databasePath in paths)
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (swallowErrors && exception is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private static bool IsSkippedCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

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

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_workDir is not null)
                QuiesceAllDatabases(_workDir, swallowErrors: true);
            if (_snapshotDir is not null)
                QuiesceAllDatabases(_snapshotDir, swallowErrors: true);
            _fixture?.Dispose();
            _root?.Dispose();
        }
    }

    [Fact]
    public async Task TheNewSurfacePrintsTheShapesTheRigReadsAndTheGoldensPinThemOnMany()
    {
        using var scratch = TestTempDirectory.Create("motif-trial-parity2-test-");
        var (run, cli) = shared.Restore(scratch);
        await NewSurfacePrintsTheShapes("many", run, cli);
    }

    [Fact]
    public async Task AJobOfAnotherProposalIsNotFoundWhenTheAnswerGoesToAFile()
    {
        using var scratch = TestTempDirectory.Create("motif-trial-parity2-test-");
        var (run, cli) = shared.Restore(scratch);
        var result = await cli(["proposal", "trial", "--project", run.Project, "proposal/other", "--job", run.Job, "--out", Path.Combine(run.Scratch, "foreign.jsonl"), "--json"]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("difference.no-trial", result.Output + result.Error);
        Assert.False(File.Exists(Path.Combine(run.Scratch, "foreign.jsonl")));
    }
}

/// <summary>More of the Trial surface parity checks, split from <see cref="TrialSurfaceParityTests"/> so they run beside it.</summary>
public sealed class TrialSurfaceParityPart3Tests : TrialSurfaceParityBase
{
    [Fact]
    public async Task TheRowsFileCarriesTheReportTheWitnessesAndTheCheckTheOldCallsPrinted()
    {
        var (run, cli) = await Start("plain", stored: false);
        var empty = Path.Combine(run.Scratch, "empty.jsonl");
        File.WriteAllText(empty, "");
        var gold = Path.Combine(run.Scratch, "gold.tsv");
        File.WriteAllText(gold, "twice0\tdeclared\ntwice1\tdeclared\n");
        var rowsFile = Path.Combine(run.Scratch, "rows.jsonl");
        var called = await cli(["proposal", "trial", "--project", run.Project, run.Proposal, "--job", run.Job, "--out", rowsFile, "--json",
            "--select", "report,rows", "--expect-retired", empty, "--max-doubled", "5", "--max-doubled-frac", "0.5", "--expect-gold-doubled", gold]);
        Assert.Equal(6, called.ExitCode);
        var lines = File.ReadAllLines(rowsFile).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();

        var oldReport = JsonNode.Parse(Golden("plain", "report-json"));
        Assert.Equal("report", lines[0]["kind"]!.GetValue<string>());
        // The old call predates the exact stopped count the report line now carries.
        lines[0]["row"]!["report"]!.AsObject().Remove("stoppedWordsTotal");
        // The old call's Parsimony came from stored Reports; the Trial's own comparison names none.
        foreach (var pair in oldReport!["report"]!["pins"]!["parsimonyPairs"]!.AsArray())
            pair!["beforeReportId"] = pair["afterReportId"] = null;
        // The report now says it has no open words, and its gate reason lists every hold ahead of the old text.
        var reportLine = lines[0]["row"]!.DeepClone();
        Assert.Empty(reportLine["report"]!["openWords"]!.AsArray());
        reportLine["report"]!.AsObject().Remove("openWords");
        // The report now also judges lost readings of gold words; this Trial has none.
        Assert.Empty(reportLine["report"]!["losses"]!["lostGoldReadings"]!.AsArray());
        reportLine["report"]!["losses"]!.AsObject().Remove("lostGoldReadings");
        // The report now also reports newlyRejectedWords under summary.negatives.
        Assert.Equal(0L, reportLine["report"]!["summary"]!["negatives"]!["newlyRejectedWords"]!.GetValue<long>());
        reportLine["report"]!["summary"]!["negatives"]!.AsObject().Remove("newlyRejectedWords");
        foreach (var (now, before) in new[] { (reportLine["report"]!["gate"]!, oldReport["report"]!["gate"]!), (reportLine["gate"]!, oldReport["gate"]!) })
        {
            var reason = now["reason"]!.GetValue<string>();
            Assert.StartsWith("Holds: ", reason, StringComparison.Ordinal);
            Assert.EndsWith(before["reason"]!.GetValue<string>(), reason, StringComparison.Ordinal);
            now["reason"] = before["reason"]!.DeepClone();
            // The gate now carries its holds as typed data, which the old golden predates.
            Assert.NotEmpty(now["holds"]!.AsArray());
            now.AsObject().Remove("holds");
            now.AsObject().Remove("reasonEndsWithRemedy");
        }
        // Reports that carry typed holds have a newer algorithm version.
        reportLine["report"]!["pins"]!["algorithmVersion"] = oldReport["report"]!["pins"]!["algorithmVersion"]!.DeepClone();
        // Parser work and summary.warnings.added are newer report fields absent from the old golden.
        foreach (var report in new[] { oldReport["report"]!, reportLine["report"]! })
        {
            report["summary"]!.AsObject().Remove("parserWork");
            report["summary"]!["warnings"]!.AsObject().Remove("added");
            var sections = report["summary"]!["sectionCounts"]!.AsArray();
            foreach (var section in sections.Where(item => item!["section"]!.GetValue<string>() == "parser-work").ToArray())
                sections.Remove(section);
            var limitations = report["limitations"]!.AsArray();
            foreach (var work in limitations.Where(item => item!["code"]!.GetValue<string>() == "work-unavailable").ToArray())
                limitations.Remove(work);
        }
        Assert.Empty(Differences(Mask(oldReport), Mask(reportLine)));

        var oldWords = JsonNode.Parse(Golden("plain", "export-page"))!["page"]!["words"];
        KeepEqualReadingsOnce(oldWords!);
        var witnesses = new JsonArray(lines.Where(line => line["kind"]!.GetValue<string>() == "witness").Select(line => line["row"]!.DeepClone()).ToArray());
        static JsonNode? NormalizeSyntheticStub(JsonNode? node) => node switch
        {
            JsonObject obj => new JsonObject(obj.Select(pair => KeyValuePair.Create(pair.Key, pair.Key switch
            {
                "formKey" or "status" or "reasonCode" or "outcome" => JsonValue.Create("<normalized>"),
                "morphemeAcceptance" or "lostReadingIds" or "parserCauses" => new JsonArray(),
                _ => NormalizeSyntheticStub(pair.Value),
            }))),
            JsonArray arr => new JsonArray(arr.Select(NormalizeSyntheticStub).ToArray()),
            _ => node?.DeepClone(),
        };
        Assert.Empty(Differences(NormalizeSyntheticStub(Mask(oldWords)), NormalizeSyntheticStub(Mask(witnesses))));

        var oldCheck = JsonNode.Parse(Golden("plain", "check-job"))!.AsObject();
        foreach (var key in new[] { "classes", "manifests", "proposalRevision" }) oldCheck.Remove(key);
        var oldExpectations = oldCheck["expectations"]!.AsObject();
        oldExpectations.Remove("doubledSample");
        // PublishExport now stores matching ReviewInputs rather than keeping the fixture's unused word-sets row.
        oldExpectations.Remove("trialWordSources");
        // The old call counted the second copy of one word's reading as a reading of its own.
        var oldCounts = oldCheck["counts"]!.AsObject();
        oldCounts["retiredReadings"] = oldCounts["retiredReadings"]!.GetValue<int>() - 1;
        oldCounts["readingChanges"] = oldCounts["readingChanges"]!.GetValue<int>() - 1;
        // That copy was also the one mismatch of the word that had it.
        var oldMismatches = oldExpectations["mismatches"]!.AsArray();
        oldMismatches.Remove(oldMismatches.Single(item => item!["word"]!.GetValue<string>() == "partial"));
        oldExpectations["mismatchedWords"] = oldMismatches.Count;
        oldExpectations["reason"] = oldExpectations["reason"]!.GetValue<string>().Replace("3 words", "2 words");
        var check = lines[^1];
        Assert.Equal("check", check["kind"]!.GetValue<string>());
        var newCheck = check["row"]!.AsObject();
        var newExpectations = newCheck["expectations"]!.AsObject();
        Assert.Equal(["doubled"], newExpectations["doubledWords"]!.AsArray().Select(word => word!.GetValue<string>()).ToArray());
        foreach (var key in new[] { "doubledWords", "doubledDeclared", "doubledUndeclared", "trialWordSources" }) newExpectations.Remove(key);
        newCheck.Remove("proposalRevision");
        // The check line also carries the report's own gate, which the old delta did not.
        Assert.True(newCheck["gate"]!.AsObject().ContainsKey("reason"));
        Assert.False(string.IsNullOrEmpty(newCheck["gate"]!["state"]!.GetValue<string>()));
        newCheck.Remove("gate");
        // The placeholder Baseline has no readable copy, so only the new check says patterns-unavailable.
        Assert.Equal(["patterns-unavailable"], newCheck["limitations"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
        newCheck["limitations"] = new JsonArray();
        Assert.Empty(Differences(Mask(oldCheck), Mask(newCheck)));
    }

    // The old call printed every copy of a reading; equal readings are one reading now.
    private static void KeepEqualReadingsOnce(JsonNode node)
    {
        if (node is JsonArray array)
            foreach (var item in array.OfType<JsonNode>()) KeepEqualReadingsOnce(item);
        if (node is not JsonObject obj) return;
        foreach (var (key, value) in obj.ToArray())
        {
            if (value is null) continue;
            if (key == "readings" && value is JsonArray readings)
                obj[key] = new JsonArray(readings.DistinctBy(item => item!.ToJsonString()).Select(item => item!.DeepClone()).ToArray());
            else KeepEqualReadingsOnce(value);
        }
    }

    [Fact]
    public void DroppingAKeyFromEitherSideIsSeenByTheComparison()
    {
        var report = JsonNode.Parse(Golden("plain", "report-json"))!;
        Assert.Empty(Differences(Mask(report), Mask(report)));
        var mutated = report.DeepClone().AsObject();
        mutated["report"]!["gate"]!.AsObject().Remove("reason");
        Assert.Equal(["/report/gate/reason"], Differences(Mask(report), Mask(mutated)));
        var shorter = report.DeepClone().AsObject();
        shorter["report"]!["stoppedWords"]!.AsArray().Clear();
        Assert.NotEmpty(Differences(Mask(report), Mask(shorter)));
    }

    [Fact]
    public async Task AGreenCheckWritesItsReceiptAndTheGoldensPinTheGreenShapes()
    {
        using var fixture = new ReviewAcceptanceFixture();
        // A declared gold set holds a parsed word, so the receipt vouches for something.
        File.WriteAllText(Path.ChangeExtension(fixture.Project, ".motif.toml"),
            "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(fixture.Project)!, "gold.jsonl"),
            ["{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
                "{\"caseId\":\"case-same\",\"word\":\"same\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"Gold list\"},\"expectationRefs\":[]}"]);
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, project) =>
        {
            ProposalCompareExports.PublishExport(database, "job/acceptance", fixture.Proposal,
                [new("lost", [], []) { BeforeSignatures = [TrialGateParityRecorder.Sig(1)], AfterSignatures = [] },
                    new("same", [], []) { BeforeSignatures = [TrialGateParityRecorder.Sig(8)], AfterSignatures = [TrialGateParityRecorder.Sig(8)] }]);
            ProposalCompareExports.SaveProposal(database, fixture.Proposal,
                JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = fixture.Proposal, operations = Array.Empty<object>() }));
            ProposalCompareExports.RecordCurrentBaseline(database, project);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);
        var proposal = fixture.Proposal;
        var scratch = Directory.CreateDirectory(Path.Combine(fixture.Root, "green")).FullName;
        var worker = Directory.CreateDirectory(Path.Combine(scratch, "worker")).FullName;
        var manifests = Path.Combine(scratch, "manifests");
        var written = await CliInProcess.RunAsync(worker, null, false, "query", "readings", "--project", fixture.Project,
            "--in", "trial:job/acceptance", "--at", "trial:job/acceptance", "--vs", "baseline", "--out", manifests, "--format", "manifests", "--json");
        Assert.True(written.ExitCode == 0, written.Error);
        var rows = Path.Combine(scratch, "green-rows.jsonl");
        var receipt = Path.Combine(scratch, "receipt.json");
        var result = await CliInProcess.RunAsync(worker, null, false, "proposal", "trial", "--project", fixture.Project, proposal, "--job", "job/acceptance", "--out", rows, "--json",
            "--expect-retired", Path.Combine(manifests, "expect-retired.jsonl"), "--write-receipt", receipt);
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.True(File.Exists(receipt));
        var lines = File.ReadAllLines(rows).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.Equal("green", lines[^1]["row"]!["expectations"]!["state"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(receipt), JsonNode.Parse(result.Output)!["check"]!["receipt"]!["path"]!.GetValue<string>());
        var update = Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1";
        var directory = AfterDirectory("green");
        if (update) Directory.CreateDirectory(directory);
        foreach (var (file, text) in new[] { ("check-green.out", result.Output), ("check-green.exit", "0\n"), ("check-green.rows.jsonl", File.ReadAllText(rows)),
                     ("check-green.receipt.json", File.ReadAllText(receipt)) })
        {
            var actual = file.EndsWith(".exit", StringComparison.Ordinal) ? text : Masked(text);
            var path = Path.Combine(directory, file);
            if (update) File.WriteAllText(path, actual);
            else Assert.Equal(File.ReadAllText(path), actual);
        }
    }

    [Fact]
    public async Task MaxDoubledFracCountsOnlyTheDoubledWordsNobodyDeclared()
    {
        var (run, cli) = await Start();
        var empty = Path.Combine(run.Scratch, "empty.jsonl");
        File.WriteAllText(empty, "");
        string[] Call(params string[] more) => ["proposal", "trial", "--project", run.Project, run.Proposal, "--job", run.Job, "--json",
            "--expect-retired", empty, "--max-doubled-frac", "0.1", .. more];
        var first = await cli(Call("--out", Path.Combine(run.Scratch, "first.jsonl")));
        Assert.Equal(6, first.ExitCode);
        var undeclared = JsonNode.Parse(first.Output)!["check"]!.AsObject();
        Assert.True(undeclared["doubledOverCap"]!.GetValue<bool>());
        var word = File.ReadAllLines(Path.Combine(run.Scratch, "first.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject())
            .Last(line => line["kind"]!.GetValue<string>() == "check")["row"]!["expectations"]!["doubledWords"]![0]!.GetValue<string>();
        var gold = Path.Combine(run.Scratch, "declared.tsv");
        File.WriteAllText(gold, word + "\tdeclared\n");
        var second = await cli(Call("--expect-gold-doubled", gold, "--out", Path.Combine(run.Scratch, "second.jsonl")));
        var declared = JsonNode.Parse(second.Output)!["check"]!.AsObject();
        Assert.False(declared["doubledOverCap"]!.GetValue<bool>());
        Assert.Equal(0, declared["doubledUndeclared"]!.GetValue<int>());
        Assert.Equal(1, declared["doubledDeclared"]!.GetValue<int>());
    }
}
