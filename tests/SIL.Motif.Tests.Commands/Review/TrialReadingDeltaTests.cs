using System.Collections.Immutable;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed partial class TrialReadingDeltaTests(
    PristineProjectFixture pristine,
    TrialReadingDeltaTests.SharedAcceptanceFixture sharedAcceptance)
    : IClassFixture<PristineProjectFixture>, IClassFixture<TrialReadingDeltaTests.SharedAcceptanceFixture>
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    public sealed record RestoredProject(string Root, string Project);

    public sealed class SharedAcceptanceFixture : IDisposable
    {
        private readonly string _snapshotRoot = MachineScope.UniqueScratch("motif-delta-snapshots-");
        private readonly string _acceptanceSnapshotDir;
        private readonly string _sqliteWorkDir;
        private readonly string _sqliteSnapshotDir;
        private ReviewAcceptanceFixture? _inner;
        private string? _sqliteProject;

        public SharedAcceptanceFixture()
        {
            _acceptanceSnapshotDir = Path.Combine(_snapshotRoot, "acceptance-snapshot");
            _sqliteWorkDir = Path.Combine(_snapshotRoot, "sqlite-work");
            _sqliteSnapshotDir = Path.Combine(_snapshotRoot, "sqlite-snapshot");
        }

        public ReviewAcceptanceFixture Inner => Restore();

        internal ReviewAcceptanceFixture Restore()
        {
            if (_inner is null)
            {
                var created = new ReviewAcceptanceFixture();
                try
                {
                    SnapshotDirectoryAtomic(created.Root, created.Project, _acceptanceSnapshotDir);
                    _inner = created;
                }
                catch
                {
                    TryDeleteDirectory(_acceptanceSnapshotDir);
                    created.Dispose();
                    throw;
                }
            }
            else
            {
                _ = RestoreDirectory(_acceptanceSnapshotDir, _inner.Root);
            }
            return _inner;
        }

        internal RestoredProject RestoreSqlite()
        {
            if (_sqliteProject is null)
            {
                TryDeleteDirectory(_sqliteWorkDir);
                Directory.CreateDirectory(_sqliteWorkDir);
                var project = Path.Combine(_sqliteWorkDir, "project.fwdata");
                try
                {
                    File.WriteAllText(project, string.Empty);
                    var initialized = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
                        (_, _) => CommandOutcome<string>.Success(""));
                    Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
                    SnapshotDirectoryAtomic(_sqliteWorkDir, project, _sqliteSnapshotDir);
                    _sqliteProject = project;
                }
                catch
                {
                    TryDeleteDirectory(_sqliteWorkDir);
                    TryDeleteDirectory(_sqliteSnapshotDir);
                    throw;
                }
            }
            else
            {
                _ = RestoreDirectory(_sqliteSnapshotDir, _sqliteWorkDir);
            }
            return new RestoredProject(_sqliteWorkDir, _sqliteProject);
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
                SIL.Motif.Host.Store.MotifDatabase.CheckpointHeldExclusively(storePath);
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
            var fwDataRel = Path.GetRelativePath(snapshotDir,
                Directory.GetFiles(snapshotDir, "*.fwdata", SearchOption.AllDirectories).Single());
            var workFwDataPath = Path.Combine(workDir, fwDataRel);
            var workStorePath = StorePathFor(workFwDataPath);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                SIL.Motif.Host.Store.StoreFiles.DeleteOrphanSidecars(workStorePath);
                Directory.Delete(workDir, recursive: true);
            }
            CopyDirectory(snapshotDir, workDir);
            SIL.Motif.Host.Store.StoreFiles.DeleteOrphanSidecars(workStorePath);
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
            _inner?.Dispose();
            try { TryDeleteDirectory(_snapshotRoot); }
            catch { /* best effort cleanup of test scratch */ }
        }
    }
    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    internal static ReadingSignature Sig(int number, bool stem = true) => new([new ReadingMorpheme(Id(number), Id(900001), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, stem, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    internal static ProposalCompareExports.FormSpec Form(string form, int[] before, int[] after) =>
        new(form, [], []) { BeforeSignatures = [.. before.Select(item => Sig(item))], AfterSignatures = [.. after.Select(item => Sig(item))] };

    private static string Publish(string project, params ProposalCompareExports.FormSpec[] forms)
    {
        var id = "";
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return id;
    }

    [Fact]
    public void LostGainedChangedAndDoubledAreClassifiedFromTheRetainedEvidence()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("lost", [1], []), Form("gained", [], [2]), Form("changed", [3], [4]),
            Form("doubled", [5], [5, 6]), Form("partial", [7, 9], [7]), Form("same", [8], [8]));

        var result = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var delta = result.Value!;
        Assert.Equal(new ReadingDeltaCounts(6, 5, 1, 1, 1, 1, 0, 3, 3, 0, 0), delta.Counts);
        Assert.Equal(["lost"], delta.Classes.Single(item => item.Class == "lost").Rows.Select(row => row.Word));
        Assert.Equal(["doubled"], delta.Classes.Single(item => item.Class == "doubled").Rows.Select(row => row.Word));
        var changed = delta.Classes.Single(item => item.Class == "changed").Rows.Single();
        Assert.Equal(Sig(3).Id, changed.Retired.Single().Id);
        Assert.Equal(Sig(4).Id, changed.Added.Single().Id);
        Assert.StartsWith("case/", changed.CaseKey);
    }

    private static ReadingSignature AmbiguousSig(int number) => new([new ReadingMorpheme(Id(number), null, [Id(900001), Id(900002)],
        ReadingSenseStatus.Ambiguous, Id(number + 100), Id(number + 200), null, true, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    [Fact]
    public void AFormWhoseSenseBecameAmbiguousIsOneSenseChangeInNeitherRetiredNorAdded()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var become = new ProposalCompareExports.FormSpec("become", [], []) { BeforeSignatures = [Sig(1)], AfterSignatures = [AmbiguousSig(1)] };
        var proposal = Publish(fixture.Project, become, Form("other", [3], [4]));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.NotEqual(Sig(1).Id, AmbiguousSig(1).Id);
        Assert.Equal(Sig(1).SenseFree(), AmbiguousSig(1).SenseFree());
        Assert.Equal(1, delta.Counts.RetiredReadings);
        Assert.Equal(1, delta.Counts.AddedReadings);
        Assert.Equal(1, delta.Counts.SenseChanged);
        Assert.Equal(3, delta.Counts.ReadingChanges);
        var row = delta.Classes.Single(item => item.Class == "sense-changed").Rows.Single();
        Assert.Equal("become", row.Word);
        Assert.Equal(1, row.SenseChanged);
        Assert.Empty(row.Retired);
        Assert.Empty(row.Added);
        var change = row.SenseChanges.Single();
        Assert.Equal(Sig(1).Id, change.Before.Id);
        Assert.Equal(AmbiguousSig(1).Id, change.After.Id);
        Assert.Equal(["other"], delta.Classes.Single(item => item.Class == "changed").Rows.Select(item => item.Word));
    }

    [Fact]
    public void ThirteenSenseChangesAreNoRetiredOrAddedReadingAndAMorphChangeOnTheSameWordIs()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var forms = Enumerable.Range(1, 13).Select(number => new ProposalCompareExports.FormSpec("w" + number, [], [])
            { BeforeSignatures = [Sig(number)], AfterSignatures = [AmbiguousSig(number)] }).ToArray();
        var proposal = Publish(fixture.Project, forms);

        var senses = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(13, senses.Counts.SenseChanged);
        Assert.Equal(0, senses.Counts.RetiredReadings + senses.Counts.AddedReadings);
        Assert.Equal(13, senses.Classes.Single(item => item.Class == "sense-changed").Total);
        Assert.Equal(0, senses.Classes.Single(item => item.Class == "changed").Total);

        var mixed = new ProposalCompareExports.FormSpec("mixed", [], []) { BeforeSignatures = [Sig(1)], AfterSignatures = [AmbiguousSig(1), Sig(2)] };
        using var other = new SqliteProjectFixture();
        var real = Publish(other.Project, mixed);
        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(other.Project, ProposalId: real)).Value!;

        Assert.Equal(1, delta.Counts.SenseChanged);
        Assert.Equal(0, delta.Counts.RetiredReadings);
        Assert.Equal(1, delta.Counts.AddedReadings);
        var row = delta.Classes.Single(item => item.Class == "sense-changed").Rows.Single();
        Assert.Equal(Sig(2).Id, row.Added.Single().Id);
    }

    private static ReadingSignature CandidatesSig(int number, params int[] senses) => new([new ReadingMorpheme(Id(number), null,
        [.. senses.Select(Id)], ReadingSenseStatus.Ambiguous, Id(number + 100), Id(number + 200), null, true, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALostSenseStaysRetiredPlusAdded(bool narrowing)
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var before = narrowing ? CandidatesSig(1, 900001, 900002) : SenseSig(1, 900001);
        var after = SenseSig(1, narrowing ? 900002 : 900003);
        var proposal = Publish(fixture.Project, new ProposalCompareExports.FormSpec("word", [], [])
            { BeforeSignatures = [before], AfterSignatures = [after] });

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.SenseChanged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
    }

    [Fact]
    public void ASenseThatBecomesOneOfSeveralCandidatesIsPaired()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, new ProposalCompareExports.FormSpec("word", [], [])
            { BeforeSignatures = [SenseSig(1, 900001)], AfterSignatures = [CandidatesSig(1, 900001, 900002)] });

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(1, delta.Counts.SenseChanged);
        Assert.Equal((0, 0), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
    }

    [Fact]
    public void AMorphChangeOnAWordIsStillRetiredPlusAdded()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("morph", [1], [2]));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.SenseChanged);
        Assert.Equal((1, 1), (delta.Counts.RetiredReadings, delta.Counts.AddedReadings));
        Assert.Equal(["morph"], delta.Classes.Single(item => item.Class == "changed").Rows.Select(row => row.Word));
    }

    private static ReadingSignature SenseSig(int number, int sense) => new([new ReadingMorpheme(Id(number), Id(sense), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, true, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    [Fact]
    public void SeveralReadingsOfOneSenseFreeIdentityPairOneToOneAndTheRestStayUnpaired()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var form = new ProposalCompareExports.FormSpec("many", [], [])
        {
            BeforeSignatures = [SenseSig(1, 900001), SenseSig(1, 900002), SenseSig(1, 900003)],
            AfterSignatures = [AmbiguousSig(1), CandidatesSig(1, 900001, 900002, 900003)]
        };
        var proposal = Publish(fixture.Project, form);

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(1, delta.Counts.RetiredReadings);
        Assert.Equal(0, delta.Counts.AddedReadings);
        Assert.Equal(2, delta.Counts.SenseChanged);
        Assert.Equal(3, delta.Counts.ReadingChanges);
        Assert.Equal(2, delta.Classes.Single(item => item.Class == "sense-changed").Rows.Single().SenseChanged);
    }

    [Fact]
    public void ReadingsThatDifferBeyondSenseAreNotPaired()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, new ProposalCompareExports.FormSpec("apart", [], [])
            { BeforeSignatures = [Sig(1)], AfterSignatures = [AmbiguousSig(2)] });

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(0, delta.Counts.SenseChanged);
        Assert.Equal(2, delta.Counts.ReadingChanges);
    }

    [Fact]
    public void ManifestsMatchTheLaneFormatAndEnumerateTheWholeDelta()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("lost", [1], []), Form("changed", [3], [4]), Form("partial", [7, 9], [7]));
        var directory = Path.Combine(fixture.Root, "manifests");

        var result = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var retired = File.ReadAllLines(Path.Combine(directory, "expect-retired.jsonl"));
        Assert.Equal(["changed", "lost", "partial"], retired.Select(line => line[10..line.IndexOf('"', 10)]));
        Assert.Equal(ReadingManifestFormat.Row("partial", Sig(9), 1, null, ReadingMechanisms.Unclassified), retired[2]);
        var partial = System.Text.Json.Nodes.JsonNode.Parse(retired[2])!.AsObject();
        Assert.Equal(1, (int)partial["count"]!);
        Assert.Equal(ReadingMechanisms.Unclassified, (string?)partial["mechanism"]);
        Assert.Single(File.ReadAllLines(Path.Combine(directory, "expect-added.jsonl")));
        Assert.Equal(3, result.Value!.Manifests[0].Rows);
        Assert.Equal(1, result.Value.Manifests[1].Rows);
        Assert.All(retired, line => Assert.True(ReadingManifestFormat.TryParseRow(line, out _, out _, out _)));
    }

    private static ReadingSignature Chain(params int[] entries) => new([.. entries.Select((entry, index) => new ReadingMorpheme(
        Id(entry), Id(900001), [], ReadingSenseStatus.Resolved, Id(entry + 100 + (entry >= 500 ? 1 : 0)), Id(entry + 200), null,
        index == 0, null, []))]);

    [Fact]
    public void EveryManifestRowCarriesItsMechanismAndTheSummaryCountsEachClass()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        ReadingSignature Msa(int msa) => new([new ReadingMorpheme(Id(1), Id(900001), [], ReadingSenseStatus.Resolved, Id(msa), Id(201), null, true, null, [])]);
        ProposalCompareExports.FormSpec Swap(string form, ReadingSignature before, ReadingSignature after) =>
            new(form, [], []) { BeforeSignatures = [before], AfterSignatures = [after] };
        var proposal = Publish(fixture.Project,
            Swap("collapse", Chain(1, 2, 3), Chain(1, 3)), Swap("retarget", Msa(101), Msa(102)),
            Swap("reanalysis", Chain(1, 2), Chain(1, 4)), Form("lost", [9], []));
        var directory = Path.Combine(fixture.Root, "mechanisms");

        var result = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        string Mechanism(string file, string word) => Rows(directory, file).Select(line => System.Text.Json.Nodes.JsonNode.Parse(line)!)
            .Single(row => (string?)row["word"] == word)["mechanism"]!.GetValue<string>();
        Assert.Equal("ghost-collapse", Mechanism("expect-retired.jsonl", "collapse"));
        Assert.Equal("ghost-collapse", Mechanism("expect-added.jsonl", "collapse"));
        Assert.Equal("msa-retarget", Mechanism("expect-retired.jsonl", "retarget"));
        Assert.Equal("reanalysis", Mechanism("expect-added.jsonl", "reanalysis"));
        Assert.Equal("unclassified", Mechanism("expect-retired.jsonl", "lost"));
        var retired = result.Value!.Manifests[0].ByMechanism;
        Assert.Equal(ReadingMechanisms.All, retired.Select(item => item.Mechanism));
        Assert.Equal([1L, 1L, 1L, 0L, 0L, 0L, 1L], retired.Select(item => item.Rows));
        Assert.Equal(4, retired.Sum(item => item.Readings));
        Assert.All(Rows(directory, "expect-retired.jsonl"), line => Assert.True(ReadingManifestFormat.TryParseRow(line, out _, out _, out _)));
    }

    [Fact]
    public void AReadingWithoutACompleteIdentityRefusesManifestsAndIsCounted()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var partial = new ProposalCompareExports.FormSpec("odd", [], []) { BeforeSignatures = [ProposalCompareExports.Signature(5)], AfterSignatures = [] };
        var proposal = Publish(fixture.Project, partial, Form("lost", [1], []));
        var request = new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal);

        Assert.Equal(1, TrialReadingDelta.Read(request).Value!.Counts.Unmeasured);
        var refused = TrialReadingDelta.ReadAndWrite(request, Path.Combine(fixture.Root, "none"));

        Assert.Equal(RefusalCodes.TrialCheckIncomplete, refused.Refusal?.Code);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "none")));
    }

    private static string[] Rows(string directory, string file) => File.ReadAllLines(Path.Combine(directory, file));

    private static void DeclareGate(string project, params (string Id, string Role, string[] Words)[] sets)
    {
        var located = new SIL.Motif.Contract.Projects.ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        var directory = Path.GetDirectoryName(project)!;
        var toml = new System.Text.StringBuilder("[gate]\nword-sets = [" + string.Join(", ", sets.Select(set => $"\"{set.Id}\"")) + "]\n");
        foreach (var (id, role, words) in sets)
        {
            toml.Append($"[[review-word-set]]\nid = \"{id}\"\nname = \"{id}\"\nrole = \"{role}\"\nmanifest = \"{id}.jsonl\"\n");
            File.WriteAllLines(Path.Combine(directory, id + ".jsonl"), new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }
                .Concat(words.Select((word, index) => "{\"caseId\":\"" + id + index + "\",\"word\":\"" + word +
                    "\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}")));
        }
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(located), toml.ToString());
    }

    private static void Change(string project, Action<SIL.Motif.Host.Store.MotifDatabase, SIL.Motif.Contract.Projects.ProjectLocator> action)
    {
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            action(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    [Fact]
    public void RequestsThatNameNoTrialOrAnUnknownClassAreRefused()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        Assert.Equal(RefusalCodes.TrialCheckInvalid, TrialReadingDelta.Read(new(fixture.Project)).Refusal?.Code);
        Assert.Equal(RefusalCodes.TrialCheckInvalid,
            TrialReadingDelta.Read(new(fixture.Project, JobId: "job/x", Classes: ["nope"])).Refusal?.Code);
    }

    private static string G(int number) => CanonicalId.FromGuid(Guid.Parse($"{number:x8}-0000-0000-0102-030405060708")).Value;

    private static ReadingMorpheme Morph(int entry, int sense, int msa, int allomorph, bool stem = true, int? inflection = null,
        (int, int)? derivation = null, ReadingFeatureValue[]? features = null, int[]? candidates = null) =>
        new(G(entry), candidates is null ? G(sense) : null, candidates is null ? [] : [.. candidates.Select(G)],
            candidates is null ? ReadingSenseStatus.Resolved : ReadingSenseStatus.Ambiguous, G(msa), G(allomorph),
            inflection is { } type ? G(type) : null, stem, derivation is { } pair ? new ReadingDerivation(G(pair.Item1), G(pair.Item2)) : null,
            [.. features ?? []]);

    private static ReadingFeatureValue Feature(ReadingFeatureRole role, int[] path, int[] values) =>
        new(role, [.. path.Select(G)], [.. values.Select(G)]);

    private static string Rig(string name)
    {
        using var stream = typeof(TrialReadingDeltaTests).Assembly.GetManifestResourceStream("RigManifests." + name)!;
        return new StreamReader(stream).ReadToEnd();
    }

    // Ids a run mints differ every time; the salt stands in for a second run's fresh GUIDs.
    private static string Salted(int number, int salt) =>
        CanonicalId.FromGuid(Guid.Parse($"{number:x8}-{salt:x4}-0000-0102-030405060708")).Value;

    private string ManifestsOfOneRun(string root, string name, int salt, bool aliasCreated = true)
    {
        string G(int number) => number >= 500 ? Salted(number, salt) : Salted(number, 0);
        ReadingMorpheme Morph(int entry, int sense, int msa, int allomorph, int[]? candidates = null,
            ReadingFeatureValue[]? features = null) =>
            new(G(entry), candidates is null ? G(sense) : null, candidates is null ? [] : [.. candidates.Select(G)],
                candidates is null ? ReadingSenseStatus.Resolved : ReadingSenseStatus.Ambiguous, G(msa), G(allomorph),
                null, true, null, [.. features ?? []]);
        // Ids 1 to 3 belong to the project; 501 and up are what the Proposal creates.
        var withNewSense = new ReadingSignature([Morph(501, 504, 503, 502,
            features: [new(ReadingFeatureRole.Inflection, [G(508)], [G(509), G(1)])])]);
        var withAlternate = new ReadingSignature([Morph(501, 504, 503, 506)]);
        var onOldEntry = new ReadingSignature([Morph(1, 505, 2, 507)]);
        var ambiguous = new ReadingSignature([Morph(1, 0, 2, 3, candidates: [505, 1])]);
        (string, int)[] created =
        [
            ("lexical/lexDb/createEntries", 501), ("lexical/lexEntry/createLexemeForm", 502),
            ("lexical/lexEntry/createMorphoSyntaxAnalyses", 503), ("lexical/lexEntry/createSenses", 504),
            ("lexical/lexEntry/createSenses", 505), ("lexical/lexEntry/createAlternateForms", 506),
            ("lexical/lexEntry/createAlternateForms", 507), ("lists/cmPossibilityList/createPossibilities", 508),
            ("lists/cmPossibilityList/createPossibilities", 509),
        ];
        // A run may emit its operations in any spelling and with its own operation ids; only the entity ids matter.
        var operations = created.Select(item => (object)new
        {
            operationId = CanonicalId.Mint("operation/").Value, kind = item.Item1, entityId = G(item.Item2), after = new { },
        }).ToArray();
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = "";
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located,
            [
                new("kata", [], []) { BeforeSignatures = [], AfterSignatures = [withNewSense, withAlternate] },
                new("pata", [], []) { BeforeSignatures = [onOldEntry], AfterSignatures = [ambiguous] },
            ], operations: operations);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);
        var directory = Path.Combine(root, name);
        var result = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory,
            new ManifestOptions(AliasCreated: aliasCreated));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return File.ReadAllText(Path.Combine(directory, "expect-retired.jsonl")) + "\n" +
            File.ReadAllText(Path.Combine(directory, "expect-added.jsonl"));
    }

    [Fact]
    public void TheSameProposalRunTwiceWithFreshIdsWritesByteIdenticalManifests()
    {
        var root = MachineScope.UniqueScratch("manifest-runs-");
        try
        {
            var first = ManifestsOfOneRun(root, "one", salt: 0x1111);
            var second = ManifestsOfOneRun(root, "two", salt: 0x2222);

            Assert.Equal(first, second);
            // Every object the Proposal creates, in every field a row names it, is a label and never a minted id.
            foreach (var label in new[] { "created:0", "created:1", "created:2", "created:3", "created:4", "created:5",
                "created:6", "created:7", "created:8" })
                Assert.Contains(label, first);
            Assert.All(first.Split('\n', StringSplitOptions.RemoveEmptyEntries), line =>
                Assert.DoesNotContain(Salted(504, 0x1111), line));

            var rawOne = ManifestsOfOneRun(root, "rawone", salt: 0x1111, aliasCreated: false);
            var rawTwo = ManifestsOfOneRun(root, "rawtwo", salt: 0x2222, aliasCreated: false);
            Assert.NotEqual(rawOne, rawTwo);
            Assert.DoesNotContain("created:", rawOne);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // The fixtures come from the lane gate's local_ids and draft_manifests run on the same data.
    [Fact]
    public void ManifestsAreByteForByteWhatTheLaneGateWritesWhenTheProposalCreatesIds()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var r1 = new ReadingSignature([Morph(1, 21, 2, 3,
            features: [Feature(ReadingFeatureRole.Inflection, [31], [32, 33])])]);
        var r2 = new ReadingSignature([Morph(11, 0, 12, 13, inflection: 41, derivation: (51, 52), candidates: [22, 23],
            features: [Feature(ReadingFeatureRole.DerivationInput, [31, 32], [33, 32])])]);
        var r3 = new ReadingSignature([Morph(1, 21, 2, 3), Morph(14, 23, 12, 13, stem: false,
            features: [Feature(ReadingFeatureRole.Inflection, [31], [32])])]);
        (string, int)[] created =
        [
            ("lexical/lexDb/createEntries", 11), ("lexical/lexEntry/createMorphoSyntaxAnalyses", 12),
            ("lexical/lexEntry/createAlternateForms", 13), ("lexical/lexEntry/createSenses", 23),
            ("lists/cmPossibilityList/createPossibilities", 32), ("lists/cmPossibilityList/createPossibilities", 51), ("lexical/lexEntry/createAlternateForms", 14),
        ];
        var operations = created.Select(item => (object)new
        {
            operationId = CanonicalId.Mint("operation/").Value, kind = item.Item1, entityId = G(item.Item2), after = new { },
        }).ToArray();
        var proposal = "";
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located,
            [
                new("Kata", [], []) { BeforeSignatures = [r1, r1], AfterSignatures = [r2] },
                new("Ma\u0301ta", [], []) { BeforeSignatures = [r1], AfterSignatures = [] },
                new("pata", [], []) { BeforeSignatures = [], AfterSignatures = [r3] },
            ], operations: operations);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);
        var directory = Path.Combine(fixture.Root, "manifests");

        var result = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal), directory);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        // The lane writer has no mechanism, so the rows equal its bytes once that last member is removed.
        static string WithoutMechanism(string text) => System.Text.RegularExpressions.Regex.Replace(text, ", \"mechanism\": \"[a-z-]+\"}", "}");
        Assert.Equal(Rig("expect-retired.jsonl"), WithoutMechanism(File.ReadAllText(Path.Combine(directory, "expect-retired.jsonl"))));
        Assert.Equal(Rig("expect-added.jsonl"), WithoutMechanism(File.ReadAllText(Path.Combine(directory, "expect-added.jsonl"))));
        Assert.All(File.ReadAllLines(Path.Combine(directory, "expect-retired.jsonl")), line => JsonAssert.HasMemberOfKind(line, "mechanism", System.Text.Json.JsonValueKind.String));
        var real = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            Path.Combine(fixture.Root, "real"), new ManifestOptions(AliasCreated: false, KeepCase: true));
        Assert.True(real.Succeeded, real.Refusal?.Message);
        var added = File.ReadAllText(Path.Combine(fixture.Root, "real", "expect-added.jsonl"));
        Assert.DoesNotContain("created:", added);
        Assert.Equal("Kata", (string?)System.Text.Json.Nodes.JsonNode.Parse(added.Split('\n')[0])!["word"]);
    }

    // A Proposal that adds sense 504 to entry 1: "pata" gains it, "kata" has its sense become ambiguous with it.
    private static string ProposalCreatingASense(string project)
    {
        var added = new ReadingSignature([Morph(1, 504, 2, 3)]);
        var resolved = new ReadingSignature([Morph(1, 21, 2, 3)]);
        var ambiguous = new ReadingSignature([Morph(1, 0, 2, 3, candidates: [21, 504])]);
        var operations = new[] { ("lexical/lexEntry/createSenses", 504) }.Select(item => (object)new
        {
            operationId = CanonicalId.Mint("operation/").Value, kind = item.Item1, entityId = G(item.Item2), after = new { },
        }).ToArray();
        var proposal = "";
        Change(project, (database, located) => proposal = ProposalCompareExports.AddTrial(database, located,
        [
            new("pata", [], []) { BeforeSignatures = [], AfterSignatures = [added] },
            new("kata", [], []) { BeforeSignatures = [resolved], AfterSignatures = [ambiguous] },
        ], operations: operations));
        Change(project, (database, located) => ProposalCompareExports.RecordCurrentBaseline(database, located));
        return proposal;
    }

    private static string SenseChangeText(ReadingDelta delta) => System.Text.Json.JsonSerializer.Serialize(
        delta.Classes.Single(item => item.Class == "sense-changed").Rows.Single().SenseChanges);

    [Fact]
    public void ACreatedSenseIsTheSameCreatedLabelInSenseChangesAndInAddedRows()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = ProposalCreatingASense(fixture.Project);
        var directory = Path.Combine(fixture.Root, "manifests");

        var written = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal,
            Classes: ["sense-changed", "gained"]), directory);

        Assert.True(written.Succeeded, written.Refusal?.Message);
        var senseChanges = SenseChangeText(written.Value!);
        Assert.Contains("created:0", senseChanges);
        Assert.DoesNotContain(G(504), senseChanges);
        var addedRow = System.Text.Json.JsonSerializer.Serialize(
            written.Value!.Classes.Single(item => item.Class == "gained").Rows.Single().Added);
        Assert.Contains("created:0", addedRow);
        Assert.DoesNotContain(G(504), addedRow);
        Assert.Contains("created:0", File.ReadAllText(Path.Combine(directory, "expect-added.jsonl")));
    }

    [Fact]
    public void WithoutAliasCreatedTheSenseChangesKeepTheRealIds()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = ProposalCreatingASense(fixture.Project);

        var raw = TrialReadingDelta.ReadAndWrite(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal,
            Classes: ["sense-changed"]), Path.Combine(fixture.Root, "raw"), new ManifestOptions(AliasCreated: false));
        var plain = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, Classes: ["sense-changed"]));

        Assert.True(raw.Succeeded, raw.Refusal?.Message);
        Assert.Contains(G(504), SenseChangeText(raw.Value!));
        Assert.DoesNotContain("created:", SenseChangeText(raw.Value!));
        Assert.Equal(SenseChangeText(raw.Value!), SenseChangeText(plain.Value!));
    }

    private sealed class FakeCauses(Dictionary<string, long> tokens, Dictionary<string, string> entries,
        Dictionary<string, (string Id, string Name)[]> slots, bool canNameSlots = true,
        Dictionary<string, string[]>? formClasses = null) : IReadingCauseSource
    {
        public bool HasTokens => tokens.Count > 0;
        public bool CanNameSlots => canNameSlots;
        public long Tokens(string word) => tokens.GetValueOrDefault(word.ToLowerInvariant());
        public string? EntryLabel(string entryId) => entries.GetValueOrDefault(entryId);
        public IReadOnlyList<(string Id, string? Name)>? FormClasses(string allomorphId) =>
            formClasses is not null && formClasses.TryGetValue(allomorphId, out var found) ? [.. found.Select(cls => (cls, (string?)cls))] : null;
        public IReadOnlyList<(string Id, string? Name)>? Slots(string msaId) =>
            slots.TryGetValue(msaId, out var found) ? [.. found.Select(slot => (slot.Id, (string?)slot.Name))] : null;
    }

    private static FakeCauses Causes(Dictionary<string, long>? tokens = null, Dictionary<string, string>? entries = null,
        Dictionary<string, (string Id, string Name)[]>? slots = null, bool canNameSlots = true) =>
        new(tokens ?? [], entries ?? [], slots ?? [], canNameSlots);

    [Fact]
    public void GroupByEntryCountsRetiredAddedWordsTokensAndSamplesPerEntryMostFrequentFirst()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        // Entry 1 loses on a and b and gains on c; entry 2 changes on d; entry 3 is unchanged.
        var proposal = Publish(fixture.Project, Form("a", [1], []), Form("b", [1], []), Form("c", [], [1]),
            Form("d", [2], [3]), Form("same", [9], [9]));
        var causes = Causes(new() { ["a"] = 5, ["b"] = 7, ["c"] = 1, ["d"] = 20 },
            new() { [Id(1)] = "walk", [Id(2)] = "run" });

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "entry"), causes).Value!;

        var groups = delta.Groups!;
        Assert.Equal("entry", groups.By);
        Assert.Equal(3, groups.Total);
        Assert.Equal([Id(2), Id(3), Id(1)], groups.Rows.Select(row => row.Key));
        var walk = groups.Rows.Single(row => row.Key == Id(1));
        Assert.Equal("walk", walk.Label);
        Assert.Equal((2, 1, 3, 13), (walk.Retired, walk.Added, walk.Words, walk.Tokens));
        Assert.Equal(["b", "a", "c"], walk.SampleWords);
        var run = groups.Rows[0];
        Assert.Equal((1, 0, 1, 20), (run.Retired, run.Added, run.Words, run.Tokens));
        Assert.Equal((0, 1, 1, 20), (groups.Rows[1].Retired, groups.Rows[1].Added, groups.Rows[1].Words, groups.Rows[1].Tokens));
        Assert.All(delta.Classes, group => Assert.Empty(group.Rows));
        Assert.Equal(2, delta.Classes.Single(item => item.Class == "lost").Total);
    }

    [Fact]
    public void FormClassColumnNamesTheClassesOfEachAffixAllomorphAndSkipsStems()
    {
        var affixA = Sig(1, stem: false);
        var affixB = Sig(2, stem: false);
        var affixC = Sig(3, stem: false);
        var stem = Sig(4);
        var causes = Causes();
        var withClasses = new FakeCauses([], [], [], true, new()
        {
            [Id(201)] = [Id(50), Id(51)], [Id(202)] = [], [Id(203)] = [Id(50)],
        });

        Assert.Equal([Id(50), Id(51)], SIL.Motif.Commands.Queries.Subjects.ReadingsSubject.FormClasses(affixA, withClasses));
        Assert.Equal([ReadingDeltaGroupings.NoFormClass], SIL.Motif.Commands.Queries.Subjects.ReadingsSubject.FormClasses(affixB, withClasses));
        Assert.Equal([Id(50)], SIL.Motif.Commands.Queries.Subjects.ReadingsSubject.FormClasses(affixC, withClasses));
        Assert.Empty(SIL.Motif.Commands.Queries.Subjects.ReadingsSubject.FormClasses(stem, withClasses));
        Assert.Equal([ReadingDeltaGroupings.UnknownForm], SIL.Motif.Commands.Queries.Subjects.ReadingsSubject.FormClasses(affixA, causes));
        Assert.Contains(SIL.Motif.Contract.Query.Subjects.ReadSubjects.Readings.Columns, column => column.Name == "form-class");
    }

    private static ReadingSignature ClassedReading(int stem, int allomorph) => StemAffix(stem, 10 + allomorph, 900002, 110 + allomorph, 210 + allomorph);

    private static Dictionary<string, long> GroupCounts(string project, string job, FakeCauses causes, string group)
    {
        var plan = SIL.Motif.Contract.Query.Subjects.SubjectEngine.Plan(SIL.Motif.Contract.Query.Subjects.ReadSubjects.Readings,
            new(SIL.Motif.Contract.Query.Subjects.ReadSubjects.Readings.Name, Group: [group])).Value!;
        var outcome = TrialReadingDelta.ReadMeasured(project, job, new ManifestOptions(AliasCreated: false), false, false, false, measure =>
        {
            var rows = SIL.Motif.Commands.Queries.Subjects.ReadingsSubject.Rows(measure with { Causes = causes });
            var result = SIL.Motif.Contract.Query.Subjects.SubjectEngine.Run(plan, rows).Value!;
            return CommandOutcome<System.Text.Json.Nodes.JsonObject>.Success(SIL.Motif.Contract.Query.Subjects.SubjectEngine.Page(plan, result, new()));
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var key = SIL.Motif.Contract.Query.Subjects.SubjectNaming.CamelCase(group);
        return outcome.Value!["groups"]!.AsArray().ToDictionary(item => item![key]!.ToString(), item => (long)item!["count"]!.GetValue<int>());
    }

    [Fact]
    public void FormClassGroupsSumToTheRowTotalForOneClassAffixesAndCountATwoClassWordInBoth()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var (one, two) = (Id(50), Id(51));
        var causes = new FakeCauses([], [], [], true, new() { [Id(211)] = [one], [Id(212)] = [two], [Id(213)] = [one, two] });

        const string single = "job/00000000-0000-0000-0000-0000000000f1";
        Change(fixture.Project, (database, located) => ProposalCompareExports.AddTrial(database, located,
        [
            new("w1", [], []) { BeforeSignatures = [ClassedReading(1, 1)], AfterSignatures = [] },
            new("w2", [], []) { BeforeSignatures = [ClassedReading(2, 2)], AfterSignatures = [] },
            new("w3", [], []) { BeforeSignatures = [ClassedReading(3, 1)], AfterSignatures = [] },
        ], jobId: single));
        Change(fixture.Project, (database, located) => ProposalCompareExports.RecordCurrentBaseline(database, located));

        var byClass = GroupCounts(fixture.Project, single, causes, "form-class");
        Assert.Equal(new Dictionary<string, long> { [one] = 2, [two] = 1 }, byClass);
        Assert.Equal(GroupCounts(fixture.Project, single, causes, "bucket").Values.Sum(), byClass.Values.Sum());

        const string multi = "job/00000000-0000-0000-0000-0000000000f2";
        Change(fixture.Project, (database, located) => ProposalCompareExports.AddTrial(database, located,
        [
            new("w1", [], []) { BeforeSignatures = [ClassedReading(1, 1)], AfterSignatures = [] },
            new("w4", [], []) { BeforeSignatures = [ClassedReading(4, 3)], AfterSignatures = [] },
        ], jobId: multi, minute: 1));

        var overlapping = GroupCounts(fixture.Project, multi, causes, "form-class");
        Assert.Equal(new Dictionary<string, long> { [one] = 2, [two] = 1 }, overlapping);
        Assert.Equal(3, overlapping.Values.Sum());
        Assert.Equal(2, GroupCounts(fixture.Project, multi, causes, "bucket").Values.Sum());
    }

    [Fact]
    public void AStemOnlyReadingHasNoFormClassAndAnAffixOfADerivationalMsaIsSkipped()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var causes = new FakeCauses([], [], new() { [Id(111)] = [(ReadingDeltaGroupings.Derivational, "d")] }, true,
            new() { [Id(211)] = [Id(50)] });
        const string job = "job/00000000-0000-0000-0000-0000000000f3";
        Change(fixture.Project, (database, located) => ProposalCompareExports.AddTrial(database, located,
        [
            new("stem", [], []) { BeforeSignatures = [Sig(1)], AfterSignatures = [] },
            new("deriv", [], []) { BeforeSignatures = [ClassedReading(2, 1)], AfterSignatures = [] },
        ], jobId: job));
        Change(fixture.Project, (database, located) => ProposalCompareExports.RecordCurrentBaseline(database, located));

        var byClass = GroupCounts(fixture.Project, job, causes, "form-class");

        Assert.DoesNotContain(Id(50), byClass.Keys);
        Assert.Equal(0, byClass.Values.Sum());
    }

    [Fact]
    public void GroupByEntryCountsSenseChangesApartFromRetiredAndAdded()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, new ProposalCompareExports.FormSpec("sense", [], [])
            { BeforeSignatures = [SenseSig(1, 900001)], AfterSignatures = [CandidatesSig(1, 900001, 900002)] });

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "entry"),
            Causes(new() { ["sense"] = 4 })).Value!;

        var group = Assert.Single(delta.Groups!.Rows);
        Assert.Equal(Id(1), group.Key);
        Assert.Equal((0, 0, 1), (group.Retired, group.Added, group.SenseChanged));
    }

    [Fact]
    public void GroupByEntryKeepsAtMostFiveSampleWordsAndTiesBreakByKey()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var words = "abcdefg".Select(letter => Form(letter.ToString(), [1], [])).Concat([Form("z", [2], [])]).ToArray();
        var proposal = Publish(fixture.Project, words);

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "entry"), Causes()).Value!;

        Assert.Equal(["a", "b", "c", "d", "e"], delta.Groups!.Rows.Single(row => row.Key == Id(1)).SampleWords);
        Assert.Equal([Id(1), Id(2)], delta.Groups.Rows.Select(row => row.Key));
        Assert.Contains("tokens-unavailable", delta.Limitations);
    }

    [Fact]
    public void GroupByEntryHonoursClassesAndPaging()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("lost", [1], []), Form("gained", [], [2]), Form("changed", [3], [4]));
        var causes = Causes(new() { ["lost"] = 3, ["gained"] = 2, ["changed"] = 1 });

        var lostOnly = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal,
            Classes: ["lost"], GroupBy: "entry"), causes).Value!.Groups!;
        var paged = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal,
            Cursor: SIL.Motif.Contract.Responses.ResultPaging.Cursor(1), Limit: 2, GroupBy: "entry"), causes).Value!.Groups!;

        Assert.Equal([Id(1)], lostOnly.Rows.Select(row => row.Key));
        Assert.Equal(4, paged.Total);
        Assert.Equal([Id(2), Id(3)], paged.Rows.Select(row => row.Key));
    }

    [Fact]
    public void GroupBySlotUsesAffixMorphemesSlotsAndNoneForSlotlessAffixes()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        static ProposalCompareExports.FormSpec Affixed(string form, int[] before, int[] after) =>
            new(form, [], []) { BeforeSignatures = [.. before.Select(item => Sig(item, stem: false))], AfterSignatures = [.. after.Select(item => Sig(item, stem: false))] };
        var proposal = Publish(fixture.Project, Affixed("a", [1], []), Affixed("b", [2], []), Affixed("c", [], [3]), Form("stem", [4], []),
            Affixed("d", [5], []), Affixed("e", [6], []));
        var causes = Causes(new() { ["a"] = 4, ["b"] = 9, ["c"] = 1, ["d"] = 2, ["e"] = 3 }, slots: new()
        {
            [Id(101)] = [(Id(500), "Number")],
            [Id(102)] = [],
            [Id(103)] = [(Id(500), "Number"), (Id(501), "Case")],
            [Id(105)] = [("(derivational)", "")],
        });

        var groups = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "slot"), causes)
            .Value!.Groups!;

        Assert.Equal(["(no slot)", Id(500), "(unknown msa)", "(derivational)", Id(501)], groups.Rows.Select(row => row.Key));
        Assert.Equal((1, 0, 1, 9), (groups.Rows[0].Retired, groups.Rows[0].Added, groups.Rows[0].Words, groups.Rows[0].Tokens));
        var number = groups.Rows[1];
        Assert.Equal("Number", number.Label);
        Assert.Equal((1, 1, 2, 5), (number.Retired, number.Added, number.Words, number.Tokens));
        Assert.Equal((0, 1), (groups.Rows[4].Retired, groups.Rows[4].Added));
    }

    [Fact]
    public void GroupByEntryCountsAWordOnceWhenItsSpellingsDifferOnlyInCase()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("Walk", [1], []), Form("walk", [1], []));
        var causes = Causes(new() { ["walk"] = 6 });

        var group = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "entry"), causes)
            .Value!.Groups!.Rows.Single();

        Assert.Equal((2, 1, 6), (group.Retired, group.Words, group.Tokens));
        Assert.Single(group.SampleWords);
    }

    [Fact]
    public void GroupByRuleIsRefusedBecauseAReadingNamesNoRule()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("a", [1], []));

        var result = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "rule"));

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.TrialDeltaGroupUnsupported, result.Refusal!.Code);
    }

    [Fact]
    public void GroupByAnythingElseIsAnInvalidRequest()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("a", [1], []));

        var result = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "word"));

        Assert.Equal(RefusalCodes.TrialCheckInvalid, result.Refusal!.Code);
    }

    [Fact]
    public void GroupBySlotIsRefusedWhenTheBaselineProjectCannotBeRead()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("a", [1], []));

        var result = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "slot"),
            Causes(canNameSlots: false));

        Assert.Equal(RefusalCodes.TrialDeltaGroupUnsupported, result.Refusal!.Code);
    }

    [Fact]
    public void GroupByEntryFromTheRealBaselineWorksWithoutNamesWhenTheBaselineHasNoProject()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("a", [1], []));

        var result = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal, GroupBy: "entry"));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var group = result.Value!.Groups!.Rows.Single();
        Assert.Equal((Id(1), null, 1, 1, 0), (group.Key, group.Label, group.Retired, group.Words, group.Tokens));
        Assert.Contains("tokens-unavailable", result.Value.Limitations);
    }

    [Fact]
    public void ScreenedTrialSkipsUnaffectedWordsWithoutUnmeasuredOrFormUnfinished()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('a', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('a', 64));
        var baselineJson = System.Text.Json.JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var allWords = new[] { "Affected", "affected", "Unscreened", "unscreened", "gate" };
        var screenedWords = new[] { "Affected", "affected", "gate" };
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord("Affected", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("affected", parsed: true, work: 100, signature: sig, lowercaseOf: "Affected"),
            ProposalCompareExports.SyntheticWord("Unscreened", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("unscreened", parsed: true, work: 100, signature: sig, lowercaseOf: "Unscreened"),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord("Affected", parsed: false, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("affected", parsed: true, work: 100, signature: sig, lowercaseOf: "Affected"),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = screenedWords.Select((w, i) =>
            new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();
        const string jobId = "job/screened-delta";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var fullScope = ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            var screenScope = ScopeCodec.Write(new StoredScope.Trial("screen", screenedWords, [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            assessments.Record(ProposalCompareExports.NewTestAssessment("scr-before", null, baselineJson, fullScope,
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("scr-after", "scr-before", baselineJson, screenScope,
                Selection.Create("screen", screenedWords), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["scr-before"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], ["scr-before"])],
                Affected = new TrialAffected("affected", TrialUniverse.Affected, 2, 5, AffectedSet.Digest(screenedWords), null,
                    [], new TrialAffectedMarks(2, 2, 0), new TrialAffectedScreen("screen", 0.1)),
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "scr-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], ["scr-after"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i == 2 ? 4 : i].Word, baseRows[i == 2 ? 4 : i].Outcome, baseRows[i == 2 ? 4 : i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []);
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId), ledger).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(0, read.Value!.Counts.Unmeasured);
        Assert.DoesNotContain("form-unfinished", read.Value.Limitations);
        Assert.Equal(1, read.Value.Counts.Lost);
        Assert.Equal(screenedWords.Length, read.Value.Counts.Measured);
    }

    [Fact]
    public void InterruptedScreenedTrialStillReportsUnfinishedRequiredWords()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var allWords = new[] { "affected", "gate", "unscreened" };
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = allWords.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 100, signature: sig)).ToArray();
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord("affected", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("gate", parsed: false, work: 100, stopped: true, signature: sig),
        };
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = new[] { "affected", "gate" }.Select((w, i) =>
            new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();
        const string jobId = "job/screened-interrupted";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var fullScope = ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            var screenScope = ScopeCodec.Write(new StoredScope.Trial("screen", ["affected", "gate"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            assessments.Record(ProposalCompareExports.NewTestAssessment("int-before", null, baselineJson, fullScope,
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("int-after", "int-before", baselineJson, screenScope,
                Selection.Create("screen", ["affected", "gate"]), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["int-before"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], ["int-before"])],
                Affected = new TrialAffected("affected", TrialUniverse.Affected, 1, 3, AffectedSet.Digest(["affected", "gate"]), null,
                    [], new TrialAffectedMarks(1, 1, 0), new TrialAffectedScreen("screen", 0.1)),
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "int-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], ["int-after"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []);
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId), ledger).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(1, read.Value!.Counts.Unmeasured);
        Assert.Contains("form-unfinished", read.Value.Limitations);
    }

    [Fact]
    public void UnscreenedNarrowTrialStillIncludesDroppedBaselineWordsFromRestrictToSelection()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var allWords = Enumerable.Range(0, 60).Select(i => $"w{i:D3}").ToArray();
        var narrowWords = allWords.Take(5).ToArray();
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = allWords.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 100, signature: sig)).ToArray();
        var afterRows = narrowWords.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 100, signature: sig)).ToArray();
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = narrowWords.Select((w, i) =>
            new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();
        const string jobId = "job/unscreened-narrow";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            assessments.Record(ProposalCompareExports.NewTestAssessment("nar-before", null, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("nar-after", "nar-before", baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("narrow", narrowWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("narrow", narrowWords), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["nar-before"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], ["nar-before"])],
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "nar-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], ["nar-after"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(allWords.Length - narrowWords.Length, read.Value!.Counts.Unmeasured);
        Assert.Contains("form-unfinished", read.Value.Limitations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScreenedTrialDetectsMissingLowercaseExpansionOfUnchangedScreenedWord(bool evictDetail)
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var allWords = new[] { "Affected", "affected", "Changed", "Unscreened", "gate" };
        var screenedWords = evictDetail ? new[] { "Affected", "gate" } : new[] { "Affected", "Changed", "gate" };
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord("Affected", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("affected", parsed: true, work: 100, stopped: evictDetail, signature: sig, lowercaseOf: "Affected"),
            ProposalCompareExports.SyntheticWord("Changed", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("Unscreened", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        // "affected" is absent from screenedWords and afterRows; only "Affected" is screened and unchanged.
        var afterRows = screenedWords.Select(w =>
            ProposalCompareExports.SyntheticWord(w, parsed: w != "Changed", work: 100, signature: sig)).ToArray();
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = screenedWords.Select((w, i) =>
            new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();
        var jobId = evictDetail ? "job/screened-lc-evicted" : "job/screened-lc-present";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            assessments.Record(ProposalCompareExports.NewTestAssessment($"lc-b-{evictDetail}", null, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment($"lc-a-{evictDetail}", $"lc-b-{evictDetail}", baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("screen", screenedWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("screen", screenedWords), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = [$"lc-b-{evictDetail}"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], [$"lc-b-{evictDetail}"])],
                Affected = new TrialAffected("affected", TrialUniverse.Affected, 1, 5, AffectedSet.Digest(screenedWords), null,
                    [], new TrialAffectedMarks(1, 1, 0), new TrialAffectedScreen("screen", 0.1)),
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { $"lc-a-{evictDetail}" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], [$"lc-a-{evictDetail}"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeByWord = baseRows.ToDictionary(w => w.Word, StringComparer.Ordinal);
            var beforeObs = planned.Select(c =>
            {
                var bw = beforeByWord[c.Word];
                return new TrialReviewObservation(c.CaseKey, bw.Word, bw.Outcome, bw.Morphology);
            }).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            if (evictDetail)
            {
                using var conn = database.OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM ReviewReportCases;";
                cmd.ExecuteNonQuery();
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(1, read.Value!.Counts.Unmeasured);
        Assert.Contains("form-unfinished", read.Value.Limitations);
    }

    [Fact]
    public void CollidingNfcAndNfdFormsWithOneUnfinishedVariantDoNotEmitFormUnfinishedWhenMeasured()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var nfc = "\u0B95\u0BCA".Normalize(System.Text.NormalizationForm.FormC);
        var nfd = "\u0B95\u0BCA".Normalize(System.Text.NormalizationForm.FormD);
        Assert.NotEqual(nfc, nfd);
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord(nfc, parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord(nfd, parsed: false, work: 100, stopped: true, signature: sig),
        };
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord(nfc, parsed: false, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord(nfd, parsed: false, work: 100, stopped: true, signature: sig),
        };
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = new[]
        {
            new ReviewPlannedCase("case-nfc", "wk-nfc", nfc, "ta", null, [], []),
            new ReviewPlannedCase("case-nfd", "wk-nfd", nfd, "ta", null, [], []),
        };
        const string jobId = "job/nfc-nfd-collision";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var scope = ScopeCodec.Write(new StoredScope.Trial("all", [nfc, nfd], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            assessments.Record(ProposalCompareExports.NewTestAssessment("nfc-b", null, baselineJson, scope,
                Selection.Create("all", [nfc, nfd]), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("nfc-a", "nfc-b", baselineJson, scope,
                Selection.Create("all", [nfc, nfd]), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["nfc-b"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("ta", [], ["nfc-b"])],
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "nfc-a" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("ta", [], ["nfc-a"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(1, read.Value!.Counts.Measured);
        Assert.Equal(1, read.Value.Counts.Lost);
        Assert.Equal(0, read.Value.Counts.Unmeasured);
        Assert.DoesNotContain("form-unfinished", read.Value.Limitations);
    }

    [Fact]
    public void PureInventoryRejectedSkippedWordsAreMeasuredWithoutFormUnfinished()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        AssessedWord Rejected(string word) => new(word, "skipped", [])
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 1, Capped: false, TimedOut: false,
                InvalidShape: true, [], []) { SchemaVersion = ParseMorphEvidence.SchemaVersion },
            ParserWork = 10,
        };
        var baseRows = new[] { Rejected("bad-char") };
        var afterRows = new[] { Rejected("bad-char") };
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = new[] { new ReviewPlannedCase("case-0", "wk-0", "bad-char", "ta", null, [], []) };
        const string jobId = "job/inventory-rejected";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var scope = ScopeCodec.Write(new StoredScope.Trial("all", ["bad-char"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            assessments.Record(ProposalCompareExports.NewTestAssessment("inv-b", null, baselineJson, scope,
                Selection.Create("all", ["bad-char"]), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("inv-a", "inv-b", baselineJson, scope,
                Selection.Create("all", ["bad-char"]), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["inv-b"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("ta", [], ["inv-b"])],
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "inv-a" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("ta", [], ["inv-a"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = new[] { new TrialReviewObservation("case-0", "bad-char", "skipped", baseRows[0].Morphology) };
            var afterObs = new[] { new TrialReviewObservation("case-0", "bad-char", "skipped", afterRows[0].Morphology) };
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(0, read.Value!.Counts.Unmeasured);
        Assert.DoesNotContain("form-unfinished", read.Value.Limitations);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ScreenedTrialWithLowercaseFormDoesNotBackExpandToOutOfScopeUppercaseOrigin(bool evictDetail, bool changedLower)
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var allWords = new[] { "SME", "sme", "SME-", "sme-", "Unscreened", "gate" };
        var screenedWords = new[] { "sme", "sme-", "gate" };
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord("SME", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("sme", parsed: true, work: 100, signature: sig, lowercaseOf: "SME"),
            ProposalCompareExports.SyntheticWord("SME-", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("sme-", parsed: true, work: 100, signature: sig, lowercaseOf: "SME-"),
            ProposalCompareExports.SyntheticWord("Unscreened", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        // Mix null and retained LowercaseOf on lowercase rows while "SME"/"SME-" stay out of scope.
        var afterRows = screenedWords.Select(w =>
            ProposalCompareExports.SyntheticWord(w, parsed: !(changedLower && w is "sme" or "sme-"), work: 100, signature: sig,
                lowercaseOf: w == "sme" ? (changedLower ? null : "SME") : w == "sme-" ? "SME-" : null)).ToArray();
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = screenedWords.Select((w, i) =>
            new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "se", null, [], [])).ToArray();
        var jobId = $"job/sme-lc-{evictDetail}-{changedLower}";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var suffix = $"{evictDetail}-{changedLower}";
            assessments.Record(ProposalCompareExports.NewTestAssessment($"sme-b-{suffix}", null, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment($"sme-a-{suffix}", $"sme-b-{suffix}", baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("screen", screenedWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("screen", screenedWords), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = [$"sme-b-{suffix}"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("se", [], [$"sme-b-{suffix}"])],
                Affected = new TrialAffected("affected", TrialUniverse.Affected, 1, 6, AffectedSet.Digest(screenedWords), null,
                    [], new TrialAffectedMarks(1, 1, 0), new TrialAffectedScreen("screen", 0.1)),
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { $"sme-a-{suffix}" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("se", [], [$"sme-a-{suffix}"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeByWord = baseRows.ToDictionary(w => w.Word, StringComparer.Ordinal);
            var beforeObs = planned.Select(c =>
            {
                var bw = beforeByWord[c.Word];
                return new TrialReviewObservation(c.CaseKey, bw.Word, bw.Outcome, bw.Morphology);
            }).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            if (evictDetail)
            {
                using var conn = database.OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM ReviewReportCases;";
                cmd.ExecuteNonQuery();
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(0, read.Value!.Counts.Unmeasured);
        Assert.DoesNotContain("form-unfinished", read.Value.Limitations);
        Assert.Equal(changedLower ? 2 : 0, read.Value.Counts.Lost);
    }

    [Fact]
    public void ScreenedTrialWithUppercaseOriginInScopeStillExpandsBeforeLowercaseFallback()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var allWords = new[] { "SME", "sme", "SME-", "sme-", "Unscreened", "gate" };
        var screenedWords = new[] { "SME", "SME-", "gate" };
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord("SME", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("sme", parsed: true, work: 100, signature: sig, lowercaseOf: "SME"),
            ProposalCompareExports.SyntheticWord("SME-", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("sme-", parsed: true, work: 100, signature: sig, lowercaseOf: "SME-"),
            ProposalCompareExports.SyntheticWord("Unscreened", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        // Omit "sme" and "sme-" from afterRows so only beforeLowercase orig -> lowers expansion can surface them.
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord("SME", parsed: false, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("SME-", parsed: false, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = screenedWords.Select((w, i) =>
            new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "se", null, [], [])).ToArray();
        const string jobId = "job/sme-orig-in-scope";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            assessments.Record(ProposalCompareExports.NewTestAssessment("sme-orig-b", null, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("sme-orig-a", "sme-orig-b", baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("screen", screenedWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("screen", screenedWords), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["sme-orig-b"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("se", [], ["sme-orig-b"])],
                Affected = new TrialAffected("affected", TrialUniverse.Affected, 1, 6, AffectedSet.Digest(screenedWords), null,
                    [], new TrialAffectedMarks(1, 1, 0), new TrialAffectedScreen("screen", 0.1)),
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "sme-orig-a" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("se", [], ["sme-orig-a"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeByWord = baseRows.ToDictionary(w => w.Word, StringComparer.Ordinal);
            var afterByWord = afterRows.ToDictionary(w => w.Word, StringComparer.Ordinal);
            var beforeObs = planned.Select(c => new TrialReviewObservation(c.CaseKey, c.Word, beforeByWord[c.Word].Outcome, beforeByWord[c.Word].Morphology)).ToArray();
            var afterObs = planned.Select(c => new TrialReviewObservation(c.CaseKey, c.Word, afterByWord[c.Word].Outcome, afterByWord[c.Word].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId, Classes: [ReadingDeltaClasses.Lost]));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(2, read.Value!.Counts.Unmeasured);
        Assert.Contains("form-unfinished", read.Value.Limitations);
        Assert.Equal(2, read.Value.Counts.Lost);
    }

    [Fact]
    public void UnscreenedDeltaTrialReportsUnchangedIncompleteLowercaseExpansionWithoutDetailRow()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var allWords = new[] { "SME", "sme", "Changed", "gate" };
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var sig = Sig(1);
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord("SME", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("sme", parsed: true, work: 100, stopped: true, signature: sig, lowercaseOf: "SME"),
            ProposalCompareExports.SyntheticWord("Changed", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        // Only "Changed" changes; "SME" and incomplete "sme" remain unchanged and omitted from detail.
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord("SME", parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("sme", parsed: true, work: 100, stopped: true, signature: sig, lowercaseOf: "SME"),
            ProposalCompareExports.SyntheticWord("Changed", parsed: false, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord("gate", parsed: true, work: 100, signature: sig),
        };
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = new[]
        {
            new ReviewPlannedCase("case-0", "wk-0", "SME", "se", null, [], []),
            new ReviewPlannedCase("case-1", "wk-1", "Changed", "se", null, [], []),
            new ReviewPlannedCase("case-2", "wk-2", "gate", "se", null, [], []),
        };
        const string jobId = "job/unscreened-lc-incomplete";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var scope = ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            assessments.Record(ProposalCompareExports.NewTestAssessment("ulc-b", null, baselineJson, scope,
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("ulc-a", "ulc-b", baselineJson, scope,
                Selection.Create("all", allWords), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["ulc-b"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("se", [], ["ulc-b"])],
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "ulc-a" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("se", [], ["ulc-a"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeByWord = baseRows.ToDictionary(w => w.Word, StringComparer.Ordinal);
            var afterByWord = afterRows.ToDictionary(w => w.Word, StringComparer.Ordinal);
            var beforeObs = planned.Select(c => new TrialReviewObservation(c.CaseKey, c.Word, beforeByWord[c.Word].Outcome, beforeByWord[c.Word].Morphology)).ToArray();
            var afterObs = planned.Select(c => new TrialReviewObservation(c.CaseKey, c.Word, afterByWord[c.Word].Outcome, afterByWord[c.Word].Morphology)).ToArray();
            var reportId = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Word FROM ReviewReportCases WHERE ReportId = $r;";
                cmd.Parameters.AddWithValue("$r", reportId.Value);
                using var reader = cmd.ExecuteReader();
                var words = new List<string>();
                while (reader.Read()) words.Add(reader.GetString(0));
                Assert.Equal(["Changed"], words);
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(1, read.Value!.Counts.Unmeasured);
        Assert.Contains("form-unfinished", read.Value.Limitations);
        Assert.Equal(1, read.Value.Counts.Lost);
    }
}
