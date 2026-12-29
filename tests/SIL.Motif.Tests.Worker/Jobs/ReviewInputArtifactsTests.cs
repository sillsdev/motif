using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Jobs;

public sealed class ReviewInputArtifactsTests : IDisposable
{
    private static readonly JsonSerializerOptions CaptureJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _root = MachineScope.UniqueScratch("motif-review-input-artifacts-");
    private readonly MotifDatabase _database;
    private readonly ITestOutputHelper _output;

    public ReviewInputArtifactsTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
    }

    public void Dispose()
    {
        _database.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void RoundTripsAllFieldsAndCasesLosslessly()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var wf1 = Guid.NewGuid();
        var wf2 = Guid.NewGuid();
        var wf3 = Guid.NewGuid();
        var wf1Id = CanonicalId.FromGuid(wf1).Value;
        var wf2Id = CanonicalId.FromGuid(wf2).Value;
        var wf3Id = CanonicalId.FromGuid(wf3).Value;

        var wk1 = WordKey("qaa", wf1);
        var wk2 = WordKey("qab", wf2);
        var wk3 = WordKey("qaa", wf3);
        var wkUnresolved = CaptureHash(new { unresolved = "ghost" });

        var membership1 = new ReviewMembership("set-a", "case-1", "reference", 3, "cell-1", "var-1", ["exp-1"])
        {
            OccurrenceId = "occ-1",
            TextId = "text-1",
            SourceLocator = "loc-1",
            Position = 42,
            LexemeId = "lex-1",
            Features = [new FeatureValue("num", "pl")],
            SourceRefs = ["cit-1", "loc-1"],
        };
        var assertion1 = new ReviewAssertion("exp-1", "reading-1",
            new ApprovedMorphology([new(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), null, ["cat"])])
            { SourceWordformGuid = wf1.ToString("D") },
            ReferenceAuthority.Human, "actor-1", "rev-1", true, false, true, ["ref-1"])
        { Context = "ctx" };

        var cases = new[]
        {
            new ReviewPlannedCase(MembershipCaseKey(wk1, "case-1"), wk1, "Cat", "qaa", wf1Id, [membership1], [assertion1])
            {
                ExplicitInput = new ExplicitTrialInput(1, "Cat"),
                Attested = true,
            },
            new ReviewPlannedCase(OrdinaryCaseKey(wk2), wk2, "Cat", "qab", wf2Id, [], [])
            {
                Attested = false,
            },
            new ReviewPlannedCase(OrdinaryCaseKey(wk3), wk3, "Dog", "qaa", wf3Id, [], [assertion1 with { Id = "exp-2" }])
            {
                Attested = true,
            },
            new ReviewPlannedCase(OrdinaryCaseKey(wkUnresolved), wkUnresolved, "ghost", null, null, [], [])
            {
                ExplicitInput = new ExplicitTrialInput(2, "ghost"),
                Attested = false,
            },
        }.OrderBy(item => item.CaseKey, StringComparer.Ordinal).ToArray();

        var sets = new[]
        {
            new ReviewSetBinding("set-a", "Controls", "reference", "sha256:m", "sha256:e", "sha256:s", ["cit-1"]),
        };
        var declaredGate = new TrialGateDeclaration("sha256:policy", "sha256:scope-gate",
            [new TrialGateSet("set-a", "sha256:s", "sha256:m", "sha256:e")])
        {
            DeclaredSets = DeclaredWordSets.Of([DeclaredWordSet.Of("set-a", "reference", ["Cat"])]),
        };
        var artifact = new ReviewInputArtifact(
            new FrozenReviewInputs("project", proposalId.Value, "sha256:scope", "sha256:manifest", "sha256:parser",
                sets, ["set-b"], cases)
            {
                DeclaredGate = declaredGate,
                GainGate = new GainGatePolicy(GainGateMode.Hold, 1.5),
                RecordImport = true,
                ParsimonyBlockOn = ["measure-a"],
                VariantForms = new Dictionary<string, string>(StringComparer.Ordinal) { ["abc"] = "form" },
            },
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["set-a"] = [10, 20, 30, 40] })
        {
            SubmittedForms = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [cases[0].CaseKey] = "Cat-sub",
                [OrdinaryCaseKey(wkUnresolved)] = "ghost-sub",
            },
            BeforeExpansionForms = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [cases[0].CaseKey] = "cat",
            },
            Baseline = new BaselineToken("project", "sha256:" + new string('a', 64), "1",
                "2026-11-07T00:00:00Z", "sha256:" + new string('b', 64)),
            BaselineSidecarDigest = "sha256:sidecar",
            Scope = new AssessmentScopeConfiguration("default", "all wordforms", "pangloss", ["analyses"],
                TimeSpan.FromSeconds(1), ParserWorkLimit.Default),
            Limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default),
            BaselineFile = "/tmp/baseline.fwdata",
            BaselineFileDigest = "sha256:baselinefile",
        };

        var reference = ReviewInputArtifacts.Store(_database, artifact);
        var loaded = ReviewInputArtifacts.Read(_database, reference);

        AssertEquivalent(artifact, loaded);
    }

    [Fact]
    public void SecondTrialOnSameBaselineReusesCatalogAndWritesUnderHalfMegabyte()
    {
        const int wordCount = 60_000;
        var cases1 = new List<ReviewPlannedCase>(wordCount + 2);
        var cases2 = new List<ReviewPlannedCase>(wordCount + 2);
        var expansions1 = new Dictionary<string, string>(StringComparer.Ordinal);
        var expansions2 = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < wordCount; i++)
        {
            var ws = i % 10 == 0 ? "qab" : "qaa";
            var guid = DeterministicGuid(i + 1);
            var wfId = CanonicalId.FromGuid(guid).Value;
            var word = i % 20 == 0 ? $"Word{i}" : $"word{i}";
            var wk = WordKey(ws, guid);
            var ck = OrdinaryCaseKey(wk);

            ReviewMembership[] memberships1 = i < 100
                ? [new ReviewMembership("gate", $"m1-{i}", "reference", 1, null, null, [])]
                : [];
            var ck1 = memberships1.Length > 0 ? MembershipCaseKey(wk, memberships1[0].CaseId) : ck;
            cases1.Add(new ReviewPlannedCase(ck1, wk, word, ws, wfId, memberships1, [])
            {
                Attested = i % 2 == 0,
                ExplicitInput = i == 0 ? new ExplicitTrialInput(1, word) : null,
            });
            if (i % 20 == 0) expansions1[ck1] = word.ToLowerInvariant();

            ReviewMembership[] memberships2 = i >= 100 && i < 200
                ? [new ReviewMembership("gate", $"m2-{i}", "reference", 1, null, null, [])]
                : [];
            var ck2 = memberships2.Length > 0 ? MembershipCaseKey(wk, memberships2[0].CaseId) : ck;
            cases2.Add(new ReviewPlannedCase(ck2, wk, word, ws, wfId, memberships2, [])
            {
                Attested = i % 2 == 0,
                ExplicitInput = i == 1 ? new ExplicitTrialInput(1, word) : null,
            });
            if (i % 20 == 0) expansions2[ck2] = word.ToLowerInvariant();
        }

        var extra1Wk = CaptureHash(new { unresolved = "proposal1-extra" });
        cases1.Add(new ReviewPlannedCase(OrdinaryCaseKey(extra1Wk), extra1Wk, "proposal1-extra", null, null, [], [])
        { ExplicitInput = new ExplicitTrialInput(2, "proposal1-extra") });
        var extra2Wk = CaptureHash(new { unresolved = "proposal2-extra" });
        cases2.Add(new ReviewPlannedCase(OrdinaryCaseKey(extra2Wk), extra2Wk, "proposal2-extra", null, null, [], [])
        { ExplicitInput = new ExplicitTrialInput(2, "proposal2-extra") });

        cases1.Sort((a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));
        cases2.Sort((a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));

        var baseline = new BaselineToken("project", "sha256:" + new string('a', 64), "1",
            "2026-11-07T00:00:00Z", "sha256:" + new string('b', 64));
        var artifact1 = new ReviewInputArtifact(
            new FrozenReviewInputs("project", CanonicalId.Mint("proposal/").Value, "scope-1", "manifest-1", null, [], [], cases1),
            new Dictionary<string, byte[]>(StringComparer.Ordinal))
        {
            BeforeExpansionForms = expansions1,
            Baseline = baseline,
        };
        var artifact2 = new ReviewInputArtifact(
            new FrozenReviewInputs("project", CanonicalId.Mint("proposal/").Value, "scope-2", "manifest-2", null, [], [], cases2),
            new Dictionary<string, byte[]>(StringComparer.Ordinal))
        {
            BeforeExpansionForms = expansions2,
            Baseline = baseline,
        };

        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        var catalogDir = Path.Combine(directory, "catalogs");

        var ref1 = ReviewInputArtifacts.Store(_database, artifact1);
        var catalogFilesAfter1 = Directory.GetFiles(catalogDir, "*.gz");
        var catalogFile = Assert.Single(catalogFilesAfter1);
        var catalogInfoBefore = new FileInfo(catalogFile);
        var trial1Bytes = new FileInfo(Path.Combine(directory, ref1.Sha256 + ".json")).Length;

        var ref2 = ReviewInputArtifacts.Store(_database, artifact2);
        var catalogFilesAfter2 = Directory.GetFiles(catalogDir, "*.gz");
        Assert.Equal(catalogFilesAfter1, catalogFilesAfter2);
        var catalogInfoAfter = new FileInfo(catalogFile);
        Assert.Equal(catalogInfoBefore.Length, catalogInfoAfter.Length);
        Assert.Equal(catalogInfoBefore.LastWriteTimeUtc, catalogInfoAfter.LastWriteTimeUtc);

        var trial2Bytes = new FileInfo(Path.Combine(directory, ref2.Sha256 + ".json")).Length;
        _output.WriteLine($"60k cases: catalog={catalogInfoBefore.Length} B, trial1={trial1Bytes} B, trial2={trial2Bytes} B");
        Assert.True(trial2Bytes < 500_000, $"Expected Trial #2 artifact < 500,000 bytes, got {trial2Bytes} bytes.");

        var read1 = ReviewInputArtifacts.Read(_database, ref1);
        var read2 = ReviewInputArtifacts.Read(_database, ref2);
        AssertEquivalent(artifact1, read1);
        AssertEquivalent(artifact2, read2);
    }

    private static ReviewInputArtifact MakeArtifact(string proposalId, string scope, string manifest, ReviewPlannedCase[] cases,
        ReviewSetBinding[]? sets = null, string[]? omittedSets = null, IReadOnlyDictionary<string, byte[]>? sources = null) =>
        new(new FrozenReviewInputs("project", proposalId, scope, manifest, null, sets ?? [], omittedSets ?? [], cases),
            sources ?? new Dictionary<string, byte[]>(StringComparer.Ordinal));

    [Fact]
    public void SweepRetainsCatalogsReferencedByLiveArtifactsAndPrunesUnreferencedCatalogs()
    {
        var (p1, p2, p3) = (CanonicalId.Mint("proposal/"), CanonicalId.Mint("proposal/"), CanonicalId.Mint("proposal/"));
        InsertProposal(p1, "proposed");
        InsertProposal(p2, "proposed");
        InsertProposal(p3, "rejected");

        var ref1 = ReviewInputArtifacts.Store(_database, MakeArtifact(p1.Value, "s1", "m1", CreateIdentityCases(5, 100, "one")));
        var ref2 = ReviewInputArtifacts.Store(_database, MakeArtifact(p2.Value, "s2", "m2", CreateIdentityCases(5, 100, "two")));
        var ref3 = ReviewInputArtifacts.Store(_database, MakeArtifact(p3.Value, "s3", "m3", CreateIdentityCases(5, 900, "three")));

        EnqueueJob("job-1", p1, ref1);
        EnqueueJob("job-2", p2, ref2);
        EnqueueJob("job-3", p3, ref3);
        InsertReviewReport("rep-3", "job-3", p3, detailAvailable: false, inputReferencesJson: "[]");

        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        var catalogDir = Path.Combine(directory, "catalogs");
        Assert.Equal(2, Directory.GetFiles(catalogDir, "*.gz").Length);

        // Sweeping drops job-3's unretained artifact and its distinct catalog while keeping shared catalog.
        ReviewInputArtifacts.Sweep(_database);
        Assert.False(File.Exists(Path.Combine(directory, ref3.Sha256 + ".json")));
        Assert.True(File.Exists(Path.Combine(directory, ref1.Sha256 + ".json")));
        Assert.True(File.Exists(Path.Combine(directory, ref2.Sha256 + ".json")));
        var sharedCatalog = Assert.Single(Directory.GetFiles(catalogDir, "*.gz"));

        // Dropping trial 1 removes artifact 1, while trial 2 keeps the shared catalog alive.
        ExecSql("UPDATE Proposals SET Status='rejected' WHERE ProposalId=$id;", ("$id", p1.Value));
        InsertReviewReport("rep-1", "job-1", p1, detailAvailable: false, inputReferencesJson: "[]");
        ReviewInputArtifacts.Sweep(_database);
        Assert.False(File.Exists(Path.Combine(directory, ref1.Sha256 + ".json")));
        Assert.True(File.Exists(Path.Combine(directory, ref2.Sha256 + ".json")));
        Assert.True(File.Exists(sharedCatalog));

        // Dropping trial 2 removes artifact 2 and sweeps the now-unreferenced shared catalog.
        ExecSql("UPDATE Proposals SET Status='rejected' WHERE ProposalId=$id;", ("$id", p2.Value));
        InsertReviewReport("rep-2", "job-2", p2, detailAvailable: false, inputReferencesJson: "[]");
        ReviewInputArtifacts.Sweep(_database);
        Assert.Empty(Directory.GetFiles(directory, "*.json"));
        Assert.Empty(Directory.GetFiles(catalogDir, "*.gz"));
    }

    [Fact]
    public void RejectsTamperedOrMissingCatalog()
    {
        var cases = CreateIdentityCases(3, seedOffset: 42, extraProposalTag: null);
        var reference = ReviewInputArtifacts.Store(_database, MakeArtifact(CanonicalId.Mint("proposal/").Value, "s", "m", cases));

        var catalogDir = Path.Combine(MotifDataPaths.ReviewInputs(_database.FullPath), "catalogs");
        var catalogFile = Assert.Single(Directory.GetFiles(catalogDir, "*.gz"));
        var originalBytes = File.ReadAllBytes(catalogFile);

        File.WriteAllBytes(catalogFile, [.. originalBytes, (byte)' ']);
        Assert.Throws<InvalidOperationException>(() => ReviewInputArtifacts.Read(_database, reference));

        var flipped = originalBytes.ToArray();
        flipped[flipped.Length / 2] ^= 0x01;
        File.WriteAllBytes(catalogFile, flipped);
        Assert.Throws<InvalidOperationException>(() => ReviewInputArtifacts.Read(_database, reference));

        // Storing again with the same catalog universe detects the corrupt catalog on disk.
        Assert.Throws<InvalidDataException>(() => ReviewInputArtifacts.Store(_database, MakeArtifact(CanonicalId.Mint("proposal/").Value, "s2", "m2", cases)));

        File.Delete(catalogFile);
        Assert.Throws<InvalidOperationException>(() => ReviewInputArtifacts.Read(_database, reference));
    }

    [Theory]
    [InlineData("{not-json", null)]
    [InlineData("""{"reviewInputs":"bad"}""", "proposal-a")]
    [InlineData("""{"reviewInputs":{"Sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"proposalJson":"{}"}""", null)]
    [InlineData("""{"reviewInputs":{"Sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"reviewBeforePartial":123}""", "proposal-a")]
    public void UnretainedFailsClosedOnCorruptTrialInputOrMissingProposalIdentity(string inputJson, string? trialProposalId)
    {
        ExecSql("""
            INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, TrialProposalId)
            VALUES ('job-bad', 'project', 'trial', 'completed', 'job-bad', '2026-11-07T00:00:00Z', '2026-11-07T00:00:00Z', $pid);
            INSERT INTO JobPayloads (JobId, InputJson) VALUES ('job-bad', $input);
            """, ("$pid", trialProposalId), ("$input", inputJson));

        using var connection = _database.OpenConnection();
        Assert.Throws<InvalidDataException>(() =>
            ReviewInputArtifacts.Unretained(connection, null, _database.FullPath));
    }

    [Fact]
    public void BoundedDecompressionAndBoundedFileReadRejectOversizedPayloads()
    {
        var raw = new byte[4096];
        var compressed = ReviewInputCatalog.CompressGZip(raw);
        Assert.Throws<InvalidDataException>(() => ReviewInputCatalog.DecompressGZip(compressed, maxDecompressedBytes: 1024));

        var filePath = Path.Combine(_root, "oversized.bin");
        File.WriteAllBytes(filePath, raw);
        Assert.Throws<InvalidDataException>(() => ReviewInputCatalog.ReadBoundedFile(filePath, maxBytes: 1024));
    }

    [Fact]
    public void SweepRetainsCatalogWhenOnlyReviewReportCitesArtifactAndSweepsOrphanedCatalogTemps()
    {
        var proposal = CanonicalId.Mint("proposal/");
        InsertProposal(proposal, "proposed");
        var cases = CreateIdentityCases(3, seedOffset: 77, extraProposalTag: null);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(
            new FrozenReviewInputs("project", proposal.Value, "s", "m", null, [], [], cases),
            new Dictionary<string, byte[]>(StringComparer.Ordinal)));

        // Retain via ReviewReports only, with no corresponding row in Jobs.
        InsertReviewReport("rep-only", "job-missing", proposal, detailAvailable: true,
            inputReferencesJson: JsonSerializer.Serialize(new[] { "sha256:" + reference.Sha256 }));

        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        var catalogDir = Path.Combine(directory, "catalogs");
        var staleTemp = Path.Combine(catalogDir, $"{new string('a', 64)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(staleTemp, [1, 2, 3]);

        ReviewInputArtifacts.Sweep(_database);
        Assert.False(File.Exists(staleTemp));
        Assert.True(File.Exists(Path.Combine(directory, reference.Sha256 + ".json")));
        Assert.Single(Directory.GetFiles(catalogDir, "*.gz"));

        ExecSql("UPDATE Proposals SET Status='rejected' WHERE ProposalId=$id;", ("$id", proposal.Value));
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE ReviewReports SET DetailAvailable = 0, InputReferencesJson = '[]' WHERE ReportId = 'rep-only';";
            command.ExecuteNonQuery();
        }
        ReviewInputArtifacts.Sweep(_database);
        Assert.Empty(Directory.GetFiles(directory, "*.json"));
        Assert.Empty(Directory.GetFiles(catalogDir, "*.gz"));
    }

    [Theory]
    [InlineData("tamper-sha")]
    [InlineData("non-hex-catalog")]
    [InlineData("non-string-catalog")]
    [InlineData("unreadable-gzip")]
    public void SweepFailsClosedAndKeepsCatalogsWhenLiveManifestCannotBeInspected(string failureMode)
    {
        var liveProposal = CanonicalId.Mint("proposal/");
        InsertProposal(liveProposal, "proposed");
        var cases = CreateIdentityCases(2, seedOffset: 500, extraProposalTag: null);
        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        Directory.CreateDirectory(directory);
        var catalogDir = Path.Combine(directory, "catalogs");
        Directory.CreateDirectory(catalogDir);

        // Keep unreferenced catalogs on disk when a retained manifest fails inspection.
        var orphanCatalog = Path.Combine(catalogDir, new string('f', 64) + ".gz");
        File.WriteAllBytes(orphanCatalog, [1, 2, 3]);

        ReviewInputReference liveRef;
        if (failureMode == "tamper-sha")
        {
            liveRef = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(
                new FrozenReviewInputs("project", liveProposal.Value, "s", "m", null, [], [], cases),
                new Dictionary<string, byte[]>(StringComparer.Ordinal)));
            var path = Path.Combine(directory, liveRef.Sha256 + ".json");
            File.WriteAllBytes(path, [.. File.ReadAllBytes(path), (byte)' ']);
        }
        else if (failureMode == "unreadable-gzip")
        {
            var bogus = Encoding.UTF8.GetBytes("not gzip");
            var digest = Convert.ToHexStringLower(SHA256.HashData(bogus));
            File.WriteAllBytes(Path.Combine(directory, digest + ".json"), bogus);
            liveRef = new ReviewInputReference(digest);
        }
        else
        {
            var json = failureMode == "non-hex-catalog"
                ? "{\"CatalogSha256\":\"not-a-hex-digest\"}"
                : "{\"CatalogSha256\":12345}";
            var gz = ReviewInputCatalog.CompressGZip(Encoding.UTF8.GetBytes(json));
            var digest = Convert.ToHexStringLower(SHA256.HashData(gz));
            File.WriteAllBytes(Path.Combine(directory, digest + ".json"), gz);
            liveRef = new ReviewInputReference(digest);
        }

        EnqueueJob("job-live", liveProposal, liveRef);
        ReviewInputArtifacts.Sweep(_database);
        Assert.True(File.Exists(orphanCatalog));
    }

    [Fact]
    public void NonWordformCorpusCasesDeduplicateViaSharedCatalogAcrossTrials()
    {
        const int wordCount = 10_000;
        var cases1 = new List<ReviewPlannedCase>(wordCount + 2);
        var cases2 = new List<ReviewPlannedCase>(wordCount + 2);
        var submitted1 = new Dictionary<string, string>(StringComparer.Ordinal);
        var submitted2 = new Dictionary<string, string>(StringComparer.Ordinal);
        var expansions1 = new Dictionary<string, string>(StringComparer.Ordinal);
        var expansions2 = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < wordCount; i++)
        {
            var word = $"corpusword{i:D5}";
            var wk = CaptureHash(new { unresolved = word });
            ReviewMembership[] m1 = i == 0 ? [new ReviewMembership("gate", "g1", "reference", 1, null, null, [])] : [];
            ReviewMembership[] m2 = i == 1 ? [new ReviewMembership("gate", "g2", "reference", 1, null, null, [])] : [];
            var ck1 = m1.Length > 0 ? MembershipCaseKey(wk, m1[0].CaseId) : OrdinaryCaseKey(wk);
            var ck2 = m2.Length > 0 ? MembershipCaseKey(wk, m2[0].CaseId) : OrdinaryCaseKey(wk);
            cases1.Add(new ReviewPlannedCase(ck1, wk, word, null, null, m1, []) { Attested = i % 3 == 0 });
            cases2.Add(new ReviewPlannedCase(ck2, wk, word, null, null, m2, []) { Attested = i % 2 == 0 });
            if (i == 0) { submitted1[ck1] = "CorpusWord00000"; expansions1[ck1] = word; }
            if (i == 1) { submitted2[ck2] = "CorpusWord00001"; expansions2[ck2] = word; }
        }
        // Cover scoped-null-ws and scoped-ws kinds too so all 3 v2 word catalog kinds round-trip cleanly.
        var nullWsKey = ReviewInputCatalog.NullWordformScopedWordKey(null, "scopednull");
        var wsKey = ReviewInputCatalog.NullWordformScopedWordKey("qaa", "scopedws");
        cases1.Add(new ReviewPlannedCase(OrdinaryCaseKey(nullWsKey), nullWsKey, "scopednull", null, null, [], []));
        cases1.Add(new ReviewPlannedCase(OrdinaryCaseKey(wsKey), wsKey, "scopedws", "qaa", null, [], []));
        cases2.Add(new ReviewPlannedCase(OrdinaryCaseKey(nullWsKey), nullWsKey, "scopednull", null, null, [], []));
        cases2.Add(new ReviewPlannedCase(OrdinaryCaseKey(wsKey), wsKey, "scopedws", "qaa", null, [], []));

        cases1.Sort((a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));
        cases2.Sort((a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));

        var artifact1 = new ReviewInputArtifact(
            new FrozenReviewInputs("project", CanonicalId.Mint("proposal/").Value, "s1", "m1", null, [], [], cases1),
            new Dictionary<string, byte[]>(StringComparer.Ordinal))
        {
            SubmittedForms = submitted1,
            BeforeExpansionForms = expansions1,
        };
        var artifact2 = new ReviewInputArtifact(
            new FrozenReviewInputs("project", CanonicalId.Mint("proposal/").Value, "s2", "m2", null, [], [], cases2),
            new Dictionary<string, byte[]>(StringComparer.Ordinal))
        {
            SubmittedForms = submitted2,
            BeforeExpansionForms = expansions2,
        };

        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        var catalogDir = ReviewInputCatalog.DirectoryFor(directory);
        var ref1 = ReviewInputArtifacts.Store(_database, artifact1);
        var catalogFiles1 = Directory.GetFiles(catalogDir, "*" + ReviewInputCatalog.FileExtension);
        var catalogFile = Assert.Single(catalogFiles1);
        var catalogBefore = new FileInfo(catalogFile);
        var trial1Bytes = new FileInfo(Path.Combine(directory, ref1.Sha256 + ".json")).Length;

        var ref2 = ReviewInputArtifacts.Store(_database, artifact2);
        var catalogFiles2 = Directory.GetFiles(catalogDir, "*" + ReviewInputCatalog.FileExtension);
        Assert.Equal(catalogFiles1, catalogFiles2);
        var catalogAfter = new FileInfo(catalogFile);
        Assert.Equal(catalogBefore.Length, catalogAfter.Length);
        Assert.Equal(catalogBefore.LastWriteTimeUtc, catalogAfter.LastWriteTimeUtc);

        var trial2Bytes = new FileInfo(Path.Combine(directory, ref2.Sha256 + ".json")).Length;
        _output.WriteLine($"10k non-WordformId cases: catalog={catalogBefore.Length} B, trial1={trial1Bytes} B, trial2={trial2Bytes} B");
        Assert.True(trial2Bytes < 100_000, $"Expected Trial #2 artifact << 100 KB, got {trial2Bytes} bytes.");

        AssertEquivalent(artifact1, ReviewInputArtifacts.Read(_database, ref1));
        AssertEquivalent(artifact2, ReviewInputArtifacts.Read(_database, ref2));

        // Corrupt v2 catalog fails closed on read.
        var original = File.ReadAllBytes(catalogFile);
        var flipped = original.ToArray();
        flipped[flipped.Length / 2] ^= 0x01;
        File.WriteAllBytes(catalogFile, flipped);
        Assert.Throws<InvalidOperationException>(() => ReviewInputArtifacts.Read(_database, ref2));
        File.Delete(catalogFile);
        Assert.Throws<InvalidOperationException>(() => ReviewInputArtifacts.Read(_database, ref2));
    }

    [Fact]
    public void SweepReleasesSupersededTrialsReviewInputWhileKeepingLatestOpenAndActive()
    {
        var proposal = CanonicalId.Mint("proposal/");
        InsertProposal(proposal, "proposed");

        var ref1 = ReviewInputArtifacts.Store(_database, MakeArtifact(proposal.Value, "s1", "m1", CreateIdentityCases(4, 10, "superseded")));
        var ref2 = ReviewInputArtifacts.Store(_database, MakeArtifact(proposal.Value, "s2", "m2", CreateIdentityCases(4, 200, "latest")));
        var ref3 = ReviewInputArtifacts.Store(_database, MakeArtifact(proposal.Value, "s3", "m3", CreateIdentityCases(4, 400, "active")));

        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = proposal.Value, operations = Array.Empty<object>() });
        var repo = new JobRepository(_database);
        repo.Create("job-1", "project", "trial",
            JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: ref1), MotifJson.CreateOptions()),
            "2026-11-07T00:01:00Z");
        repo.Create("job-2", "project", "trial",
            JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: ref2), MotifJson.CreateOptions()),
            "2026-11-07T00:02:00Z");
        repo.Create("job-3", "project", "trial",
            JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: ref3), MotifJson.CreateOptions()),
            "2026-11-07T00:03:00Z");
        ExecSql("UPDATE Jobs SET Status = 'completed' WHERE JobId IN ('job-1', 'job-2');");
        ExecSql("UPDATE Jobs SET TrialProposalId = $pid WHERE JobId IN ('job-1', 'job-2', 'job-3');", ("$pid", proposal.Value));

        // job-1's report is released and superseded by job-2's report (which is itself evicted for budget).
        ExecSql("""
            INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest,
                SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc)
            VALUES
              ('rep-1', 'project', $pid, 'job-1', 'm1', '{}', 's1', '[]', 0, 0, '2026-11-07T00:01:00Z'),
              ('rep-2', 'project', $pid, 'job-2', 'm2', '{}', 's2', '[]', 0, 0, '2026-11-07T00:02:00Z');
            """, ("$pid", proposal.Value));

        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        ReviewInputArtifacts.Sweep(_database);

        Assert.False(File.Exists(Path.Combine(directory, ref1.Sha256 + ".json")));
        Assert.True(File.Exists(Path.Combine(directory, ref2.Sha256 + ".json")));
        Assert.True(File.Exists(Path.Combine(directory, ref3.Sha256 + ".json")));
        // Only the two catalogs belonging to ref2 (latest open) and ref3 (active) remain.
        Assert.Equal(2, Directory.GetFiles(ReviewInputCatalog.DirectoryFor(directory), "*" + ReviewInputCatalog.FileExtension).Length);
    }

    [Fact]
    public void SweepKeepsArtifactWhenTrialJobAlsoOwnsTheLatestEvictedReport()
    {
        var proposal = CanonicalId.Mint("proposal/");
        InsertProposal(proposal, "proposed");

        var ref1 = ReviewInputArtifacts.Store(_database, MakeArtifact(proposal.Value, "s1", "m1", CreateIdentityCases(4, 10, "latest-multi")));
        var ref2 = ReviewInputArtifacts.Store(_database, MakeArtifact(proposal.Value, "s2", "m2", CreateIdentityCases(4, 200, "superseded-middle")));

        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = proposal.Value, operations = Array.Empty<object>() });
        var repo = new JobRepository(_database);
        repo.Create("job-1", "project", "trial",
            JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: ref1), MotifJson.CreateOptions()),
            "2026-11-07T00:01:00Z");
        repo.Create("job-2", "project", "trial",
            JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: ref2), MotifJson.CreateOptions()),
            "2026-11-07T00:02:00Z");
        ExecSql("UPDATE Jobs SET Status = 'completed', TrialProposalId = $pid WHERE JobId IN ('job-1', 'job-2');",
            ("$pid", proposal.Value));

        // rep-1a (job-1, t=1) < rep-2 (job-2, t=2) < rep-1b (job-1, t=3), all released: job-1 stays, job-2 sweeps.
        ExecSql("""
            INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest,
                SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc)
            VALUES
              ('rep-1a', 'project', $pid, 'job-1', 'm1a', '{}', 's1a', '[]', 0, 0, '2026-11-07T00:01:00Z'),
              ('rep-2',  'project', $pid, 'job-2', 'm2',  '{}', 's2',  '[]', 0, 0, '2026-11-07T00:02:00Z'),
              ('rep-1b', 'project', $pid, 'job-1', 'm1b', '{}', 's1b', '[]', 0, 0, '2026-11-07T00:03:00Z');
            """, ("$pid", proposal.Value));

        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        ReviewInputArtifacts.Sweep(_database);

        Assert.True(File.Exists(Path.Combine(directory, ref1.Sha256 + ".json")));
        Assert.False(File.Exists(Path.Combine(directory, ref2.Sha256 + ".json")));
        Assert.Single(Directory.GetFiles(ReviewInputCatalog.DirectoryFor(directory), "*" + ReviewInputCatalog.FileExtension));
    }

    [Fact]
    public void ThresholdFallbackPreservesSortedOrderForInterleavedUnresolvedAndIneligibleCases()
    {
        var candidates = new List<ReviewPlannedCase>();
        for (var i = 0; i < 40; i++)
        {
            var word = $"w{i:D2}";
            var wk = ReviewInputCatalog.UnresolvedWordKey(word);
            candidates.Add(new ReviewPlannedCase(OrdinaryCaseKey(wk), wk, word, null, null, [], []));
        }
        candidates.Sort((a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));
        var first = candidates[0];
        var last = candidates[^1];
        var mid = candidates[candidates.Count / 2];
        var ineligible = new ReviewPlannedCase(mid.CaseKey, "sha256:custom-ineligible", mid.Word, null, null, [], []);
        var cases = new[] { first, ineligible, last };
        Assert.True(ReviewInputCatalog.IsStrictlySortedByCaseKey(cases));

        var artifact = MakeArtifact(CanonicalId.Mint("proposal/").Value, "s", "m", cases);
        var reference = ReviewInputArtifacts.Store(_database, artifact);
        var loaded = ReviewInputArtifacts.Read(_database, reference);

        AssertEquivalent(artifact, loaded);
    }

    [Fact]
    public void PreservesUnsortedSyntheticCaseOrder()
    {
        var cases = new[]
        {
            new ReviewPlannedCase("c/2", "k/2", "beta", "ws", null, [], []),
            new ReviewPlannedCase("c/1", "k/1", "alpha", "ws", null, [], []),
        };
        var artifact = new ReviewInputArtifact(
            new FrozenReviewInputs("project", "proposal/1", "scope", "manifest", null, [], [], cases),
            new Dictionary<string, byte[]>(StringComparer.Ordinal));

        var reference = ReviewInputArtifacts.Store(_database, artifact);
        var loaded = ReviewInputArtifacts.Read(_database, reference);
        AssertEquivalent(artifact, loaded);
    }

    private static ReviewPlannedCase[] CreateIdentityCases(int count, int seedOffset, string? extraProposalTag)
    {
        var list = new List<ReviewPlannedCase>(count + 1);
        for (var i = 0; i < count; i++)
        {
            var guid = DeterministicGuid(seedOffset + i);
            var wk = WordKey("qaa", guid);
            list.Add(new ReviewPlannedCase(OrdinaryCaseKey(wk), wk, $"word{seedOffset + i}", "qaa",
                CanonicalId.FromGuid(guid).Value, [], []));
        }
        if (extraProposalTag is not null)
        {
            var unresolved = CaptureHash(new { unresolved = extraProposalTag });
            list.Add(new ReviewPlannedCase(OrdinaryCaseKey(unresolved), unresolved, extraProposalTag, null, null, [], []));
        }
        list.Sort((a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));
        return list.ToArray();
    }

    private static Guid DeterministicGuid(int index)
    {
        Span<byte> input = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(input, index);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return Guid.ParseExact(Convert.ToHexStringLower(hash[..16]), "N");
    }

    private static string WordKey(string writingSystemId, Guid guid) =>
        ReviewInputCatalog.IdentityWordKey(writingSystemId, CanonicalId.FromGuid(guid).Value);

    private static string OrdinaryCaseKey(string wordKey) => ReviewInputCatalog.OrdinaryCaseKey(wordKey);

    private static string MembershipCaseKey(string wordKey, string caseId) => ReviewInputCatalog.MembershipCaseKey(wordKey, caseId);

    private static string CaptureHash<T>(T value) => "sha256:" + Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, CaptureJsonOptions)));

    private static void AssertEquivalent(ReviewInputArtifact expected, ReviewInputArtifact actual)
    {
        var options = MotifJson.CreateOptions();
        Assert.Equal(JsonSerializer.Serialize(expected.Inputs, options), JsonSerializer.Serialize(actual.Inputs, options));
        Assert.Equal(expected.Sources.Keys.Order(StringComparer.Ordinal), actual.Sources.Keys.Order(StringComparer.Ordinal));
        foreach (var key in expected.Sources.Keys) Assert.Equal(expected.Sources[key], actual.Sources[key]);
        Assert.Equal(expected.SubmittedForms?.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray(),
            actual.SubmittedForms?.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray());
        Assert.Equal(expected.BeforeExpansionForms?.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray(),
            actual.BeforeExpansionForms?.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray());
        Assert.Equal(expected.Baseline, actual.Baseline);
        Assert.Equal(expected.BaselineSidecarDigest, actual.BaselineSidecarDigest);
        Assert.Equal(expected.Scope is null ? null : JsonSerializer.Serialize(expected.Scope, options),
            actual.Scope is null ? null : JsonSerializer.Serialize(actual.Scope, options));
        Assert.Equal(expected.Limits, actual.Limits);
        Assert.Equal(expected.BaselineFile, actual.BaselineFile);
        Assert.Equal(expected.BaselineFileDigest, actual.BaselineFileDigest);
    }

    private void ExecSql(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private void InsertProposal(CanonicalId id, string status) =>
        ExecSql("INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', $status);",
            ("$id", id.Value), ("$status", status));

    private void EnqueueJob(string jobId, CanonicalId proposalId, ReviewInputReference reference)
    {
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = proposalId.Value, operations = Array.Empty<object>() });
        new JobRepository(_database).RecordInterrupted(jobId, "project", "trial",
            JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: reference), MotifJson.CreateOptions()),
            "{}", "2026-11-07T00:00:00Z", JobStatus.Failed);
    }

    private void InsertReviewReport(string reportId, string jobId, CanonicalId proposalId, bool detailAvailable, string inputReferencesJson) =>
        ExecSql("""
            INSERT INTO ReviewReports (
                ReportId, ProjectKey, ProposalId, TrialJobId,
                ManifestDigest, SummaryJson, SummaryDigest, InputReferencesJson,
                DetailAvailable, DetailBytes, CreatedUtc)
            VALUES ($reportId, 'project', $proposalId, $jobId, $reportId, '{}', 'sd', $refs, $detail, 0, '2026-11-07T00:00:00Z');
            """,
            ("$reportId", reportId), ("$proposalId", proposalId.Value), ("$jobId", jobId),
            ("$refs", inputReferencesJson), ("$detail", detailAvailable ? 1 : 0));

    [Fact]
    public void InFlightPinProtectsUnreferencedArtifactAndCatalogUntilDisposed()
    {
        var wf = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var wk = WordKey("qaa", CanonicalId.Parse(wf).ToGuid());
        var cases = new[]
        {
            new ReviewPlannedCase(OrdinaryCaseKey(wk), wk, "alpha", "qaa", wf, [], []) { Attested = true },
        };
        var artifact = new ReviewInputArtifact(
            new FrozenReviewInputs("project", CanonicalId.Mint("proposal/").Value, "sha256:scope", "sha256:manifest",
                "sha256:parser", [], [], cases),
            new Dictionary<string, byte[]>(StringComparer.Ordinal));
        var reference = ReviewInputArtifacts.Store(_database, artifact);
        var directory = MotifDataPaths.ReviewInputs(_database.FullPath);
        var catalogDirectory = ReviewInputCatalog.DirectoryFor(directory);
        var artifactPath = Path.Combine(directory, reference.Sha256 + ".json");
        var catalogPath = Assert.Single(Directory.GetFiles(catalogDirectory, "*" + ReviewInputCatalog.FileExtension));

        var linkDir = Path.Combine(_root, "link-store");
        Directory.CreateSymbolicLink(linkDir, _root);
        var linkDbPath = Path.Combine(linkDir, Path.GetFileName(_database.FullPath));
        try
        {
            using (var pin = ReviewInputArtifacts.PinInFlight(linkDbPath, reference.Sha256))
            {
                using (var connection = _database.OpenConnection())
                {
                    var unretained = ReviewInputArtifacts.Unretained(connection, null, _database.FullPath);
                    Assert.DoesNotContain(artifactPath, unretained);
                    Assert.DoesNotContain(catalogPath, unretained);
                }

                ReviewInputArtifacts.TrySweep(_database);
                Assert.True(File.Exists(artifactPath));
                Assert.True(File.Exists(catalogPath));
            }

            ReviewInputArtifacts.TrySweep(_database);
            Assert.False(File.Exists(artifactPath));
            Assert.False(File.Exists(catalogPath));
        }
        finally
        {
            if (Directory.Exists(linkDir)) Directory.Delete(linkDir);
        }
    }

    [Fact]
    public void RoundTripsDeclaredOnlyFlagInUnresolvedCatalogAndExtraCases()
    {
        var cases = new List<ReviewPlannedCase>();
        for (var i = 0; i < ReviewInputCatalog.MinWordCatalogCount + 2; i++)
        {
            var word = $"ghost{i:00}";
            var wk = CaptureHash(new { unresolved = word });
            cases.Add(new ReviewPlannedCase(OrdinaryCaseKey(wk), wk, word, null, null, [], [])
            {
                DeclaredOnly = i % 3 == 0,
            });
        }
        cases.Sort((a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));
        var artifact = new ReviewInputArtifact(
            new FrozenReviewInputs("project", CanonicalId.Mint("proposal/").Value, "sha256:scope", "sha256:manifest",
                "sha256:parser", [], [], cases),
            new Dictionary<string, byte[]>(StringComparer.Ordinal));

        var reference = ReviewInputArtifacts.Store(_database, artifact);
        var loaded = ReviewInputArtifacts.Read(_database, reference);

        Assert.Equal(cases.Count, loaded.Inputs.Cases.Count);
        for (var i = 0; i < cases.Count; i++)
            Assert.Equal(cases[i].DeclaredOnly, loaded.Inputs.Cases[i].DeclaredOnly);

        var fewWk = CaptureHash(new { unresolved = "single-declared-only" });
        var few = new[]
        {
            new ReviewPlannedCase(OrdinaryCaseKey(fewWk), fewWk, "single-declared-only", null, null, [], [])
            { DeclaredOnly = true },
        };
        var fewRef = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(
            new FrozenReviewInputs("project", CanonicalId.Mint("proposal/").Value, "sha256:scope2", "sha256:manifest2",
                "sha256:parser", [], [], few),
            new Dictionary<string, byte[]>(StringComparer.Ordinal)));
        var fewLoaded = ReviewInputArtifacts.Read(_database, fewRef);
        Assert.True(Assert.Single(fewLoaded.Inputs.Cases).DeclaredOnly);
    }
}
