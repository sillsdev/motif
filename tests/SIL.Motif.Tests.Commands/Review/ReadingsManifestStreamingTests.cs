using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class ReadingsManifestStreamingTests(ITestOutputHelper output)
{
    private static string Id(int value) =>
        CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ReadingSignature MultiMorphSig(int stemSeed, int prefixSeed, int suffixSeed, int senseOffset = 0) =>
        new([
            new ReadingMorpheme(Id(prefixSeed), Id(prefixSeed + 100000), [], ReadingSenseStatus.Resolved,
                Id(prefixSeed + 200000), Id(prefixSeed + 300000), null, false, null,
                [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(11)], [Id(12), Id(13)])]),
            new ReadingMorpheme(Id(stemSeed), Id(stemSeed + 100000 + senseOffset), [], ReadingSenseStatus.Resolved,
                Id(stemSeed + 200000), Id(stemSeed + 300000), null, true, null,
                [new ReadingFeatureValue(ReadingFeatureRole.Stem, [Id(21)], [Id(22)])]),
            new ReadingMorpheme(Id(suffixSeed), Id(suffixSeed + 100000), [], ReadingSenseStatus.Resolved,
                Id(suffixSeed + 200000), Id(suffixSeed + 300000), null, false, null,
                [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(31)], [Id(32), Id(33)])]),
        ]);

    private static ReadingSignature AmbiguousSenseSig(int stemSeed, int prefixSeed, int suffixSeed, int senseA, int senseB) =>
        new([
            new ReadingMorpheme(Id(prefixSeed), Id(prefixSeed + 100000), [], ReadingSenseStatus.Resolved,
                Id(prefixSeed + 200000), Id(prefixSeed + 300000), null, false, null,
                [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(11)], [Id(12), Id(13)])]),
            new ReadingMorpheme(Id(stemSeed), null, [Id(senseA), Id(senseB)], ReadingSenseStatus.Ambiguous,
                Id(stemSeed + 200000), Id(stemSeed + 300000), null, true, null,
                [new ReadingFeatureValue(ReadingFeatureRole.Stem, [Id(21)], [Id(22)])]),
            new ReadingMorpheme(Id(suffixSeed), Id(suffixSeed + 100000), [], ReadingSenseStatus.Resolved,
                Id(suffixSeed + 200000), Id(suffixSeed + 300000), null, false, null,
                [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(31)], [Id(32), Id(33)])]),
        ]);

    private static string Sha256(string path) =>
        File.Exists(path)
            ? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))
            : "(absent)";

    [Fact]
    public void SyntheticLargeDeltaManifestsBenchmarkAndIntegrity()
    {
        var rawCount = Environment.GetEnvironmentVariable("MOTIF_2341_BENCH_WORDS");
        var wordCount = int.TryParse(rawCount, out var parsed) && parsed > 0 ? parsed : 2000;
        const string jobId = "job/00000000-0000-0000-0000-000000002341";

        using var fixture = new ReviewAcceptanceFixture();
        var sigCache = new Dictionary<(int Stem, int Prefix, int Suffix, int SenseA, int SenseB), ReadingSignature>();
        ReadingSignature CachedMulti(int stem, int prefix, int suffix)
        {
            var key = (stem, prefix, suffix, 0, 0);
            if (!sigCache.TryGetValue(key, out var sig))
                sigCache[key] = sig = MultiMorphSig(stem, prefix, suffix);
            return sig;
        }
        ReadingSignature CachedAmbig(int stem, int prefix, int suffix, int senseA, int senseB)
        {
            var key = (stem, prefix, suffix, senseA, senseB);
            if (!sigCache.TryGetValue(key, out var sig))
                sigCache[key] = sig = AmbiguousSenseSig(stem, prefix, suffix, senseA, senseB);
            return sig;
        }
        var forms = new ProposalCompareExports.FormSpec[wordCount];
        long expectedRetiredWords = 0;
        long expectedAddedWords = 0;
        for (var i = 0; i < wordCount; i++)
        {
            var word = $"w{i:D6}";
            var stem = 1000 + (i % 4000);
            var prefix = 100 + (i % 40);
            var suffixOld = 200 + (i % 60);
            var suffixNew = 300 + (i % 60);
            var mod = i % 10;
            if (mod < 3)
            {
                // Unchanged (30%)
                var sig = CachedMulti(stem, prefix, suffixOld);
                forms[i] = new(word, [], []) { BeforeSignatures = [sig], AfterSignatures = [sig] };
            }
            else if (mod < 7)
            {
                // Changed: 1 retired + 1 added (40%)
                forms[i] = new(word, [], [])
                {
                    BeforeSignatures = [CachedMulti(stem, prefix, suffixOld)],
                    AfterSignatures = [CachedMulti(stem, prefix, suffixNew)],
                };
                expectedRetiredWords++;
                expectedAddedWords++;
            }
            else if (mod == 7)
            {
                // Lost: 1 retired (10%)
                forms[i] = new(word, [], [])
                {
                    BeforeSignatures = [CachedMulti(stem, prefix, suffixOld)],
                    AfterSignatures = [],
                };
                expectedRetiredWords++;
            }
            else if (mod == 8)
            {
                // Doubled: 1 kept + 1 added (10%)
                var sig = CachedMulti(stem, prefix, suffixOld);
                forms[i] = new(word, [], [])
                {
                    BeforeSignatures = [sig],
                    AfterSignatures = [sig, CachedMulti(stem, prefix, suffixNew)],
                };
                expectedAddedWords++;
            }
            else
            {
                // Sense change (10%)
                var s1 = stem + 100000;
                var s2 = stem + 500000;
                forms[i] = new(word, [], [])
                {
                    BeforeSignatures = [CachedMulti(stem, prefix, suffixOld)],
                    AfterSignatures = [CachedAmbig(stem, prefix, suffixOld, s1, s2)],
                };
            }
        }
        sigCache.Clear();

        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.AddTrial(database, located, forms, jobId: jobId);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);
        // Release the fixture array before measuring the query itself.
        Array.Clear(forms);
        forms = [];

        using var outDir = new TempDirectory();
        if (rawCount is not null)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        var gen2Before = GC.CollectionCount(2);
        var allocatedBefore = GC.GetTotalAllocatedBytes(true);
        var managedBefore = GC.GetTotalMemory(true);

        var sw = Stopwatch.StartNew();
        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(fixture.Project, "readings", "trial:" + jobId,
                Out: outDir.Path, Format: "manifests", Force: true, In: "trial:" + jobId, Vs: "baseline"),
            TestActors.Person);
        sw.Stop();

        var managedAfter = GC.GetTotalMemory(false);
        var allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
        var gen2Delta = GC.CollectionCount(2) - gen2Before;
        var gcInfo = GC.GetGCMemoryInfo();
        var liveAfter = GC.GetTotalMemory(true);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var receipt = outcome.Value!;
        var retiredPath = Path.Combine(outDir.Path, ReadingManifestFormat.RetiredFile);
        var addedPath = Path.Combine(outDir.Path, ReadingManifestFormat.AddedFile);
        var remappedPath = Path.Combine(outDir.Path, ReadingManifestFormat.RemappedFile);
        var sensePath = Path.Combine(outDir.Path, ReadingManifestFormat.SenseChangesFile);

        var retiredSha = Sha256(retiredPath);
        var addedSha = Sha256(addedPath);
        var remappedSha = Sha256(remappedPath);
        var senseSha = Sha256(sensePath);

        var manifests = receipt["manifests"]!.AsArray();
        Assert.Equal(expectedRetiredWords, (long)manifests[0]!["rows"]!);
        Assert.Equal(expectedAddedWords, (long)manifests[1]!["rows"]!);
        Assert.Equal(retiredSha, manifests[0]!["sha256"]!.GetValue<string>());
        Assert.Equal(addedSha, manifests[1]!["sha256"]!.GetValue<string>());
        Assert.Equal(remappedSha, receipt["remapped"]!["digest"]!.GetValue<string>());
        Assert.Equal(senseSha, receipt["senseChanges"]!["digest"]!.GetValue<string>());

        var report = $"BENCH_2341 words={wordCount} readings_changed={expectedRetiredWords + expectedAddedWords + (wordCount / 10)} " +
                     $"wall_ms={sw.ElapsedMilliseconds} gen2={gen2Delta} " +
                     $"managed_before_mb={managedBefore / (1024.0 * 1024.0):F1} " +
                     $"managed_after_mb={managedAfter / (1024.0 * 1024.0):F1} " +
                     $"live_after_mb={liveAfter / (1024.0 * 1024.0):F1} " +
                     $"gc_heap_mb={gcInfo.HeapSizeBytes / (1024.0 * 1024.0):F1} " +
                     $"alloc_mb={allocatedBytes / (1024.0 * 1024.0):F1} " +
                     $"retired_sha={retiredSha} added_sha={addedSha} remapped_sha={remappedSha} sense_sha={senseSha}";
        output.WriteLine(report);
    }

    [Fact]
    public void ManifestEdgeCasesMatchNonStreamingWriterByteForByte()
    {
        using var fixture = new ReviewAcceptanceFixture();
        const string jobId = "job/00000000-0000-0000-0000-000000002342";
        var nfc = "caf\u00e9";
        var nfd = "cafe\u0301";
        var mergedEntry = Id(8801);
        var survivorEntry = Id(8802);
        var mergedMsa = Id(8901);
        var survivorMsa = Id(8902);
        var mergedAllomorph = Id(8951);
        var survivorAllomorph = Id(8952);
        var mergedSig = new ReadingSignature([new ReadingMorpheme(mergedEntry, Id(910001), [], ReadingSenseStatus.Resolved, mergedMsa, mergedAllomorph, null, true, null, [])]);
        var survivorSig = new ReadingSignature([new ReadingMorpheme(survivorEntry, Id(910001), [], ReadingSenseStatus.Resolved, survivorMsa, survivorAllomorph, null, true, null, [])]);

        var forms = new ProposalCompareExports.FormSpec[]
        {
            // Case collision: uppercase unchanged should mask lowercase changed when keepCase=false.
            new("Alpha", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(501, 10, 20)], AfterSignatures = [MultiMorphSig(501, 10, 20)] },
            new("alpha", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(501, 10, 20)], AfterSignatures = [] },
            // Case collision: both changed.
            new("Beta", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(502, 10, 20)], AfterSignatures = [MultiMorphSig(502, 10, 21)] },
            new("beta", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(503, 10, 20)], AfterSignatures = [] },
            // NFD ("cafe\u0301") sorts before NFC ("caf\u00e9") in ordinal order ('e' < '\u00e9').
            new(nfc, [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(504, 10, 20)], AfterSignatures = [MultiMorphSig(504, 10, 21)] },
            new(nfd, [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(505, 10, 20)], AfterSignatures = [] },
            // Multi-WS shared spelling: changed in ws2, unchanged in ws1.
            new("shared", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(506, 10, 20)], AfterSignatures = [MultiMorphSig(506, 10, 20)] },
            new("shared", [], [], WritingSystemId: "ws2") { BeforeSignatures = [MultiMorphSig(506, 10, 20)], AfterSignatures = [MultiMorphSig(506, 10, 22)] },
            // Multi-WS sense change.
            new("Kata", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(507, 10, 20)], AfterSignatures = [AmbiguousSenseSig(507, 10, 20, 507 + 100000, 507 + 500000)] },
            new("kata", [], [], WritingSystemId: "ws2") { BeforeSignatures = [MultiMorphSig(508, 10, 20)], AfterSignatures = [AmbiguousSenseSig(508, 10, 20, 508 + 100000, 508 + 500000)] },
            // Remapped via entry merge.
            new("merged", [], [], WritingSystemId: "ws1") { BeforeSignatures = [mergedSig], AfterSignatures = [survivorSig] },
            new("Merged", [], [], WritingSystemId: "ws1") { BeforeSignatures = [mergedSig], AfterSignatures = [survivorSig] },
            // Doubled word.
            new("dbl", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(509, 10, 20)], AfterSignatures = [MultiMorphSig(509, 10, 20), MultiMorphSig(509, 10, 23)] },
            // Gained word.
            new("gain", [], [], WritingSystemId: "ws1") { BeforeSignatures = [], AfterSignatures = [MultiMorphSig(510, 10, 20)] },
        };

        // Add enough words to cross the 512-word streaming chunk boundary with both changed and unchanged spellings.
        forms =
        [
            .. forms,
            .. Enumerable.Range(0, 620).Select(i =>
            {
                var w = $"pad{i:D4}";
                return i % 5 == 0
                    ? new ProposalCompareExports.FormSpec(w, [], [], WritingSystemId: "ws1")
                    {
                        BeforeSignatures = [MultiMorphSig(1500 + i, 10, 20)],
                        AfterSignatures = [MultiMorphSig(1500 + i, 10, 21)],
                    }
                    : new ProposalCompareExports.FormSpec(w, [], [], WritingSystemId: "ws1")
                    {
                        BeforeSignatures = [MultiMorphSig(1500 + i, 10, 20)],
                        AfterSignatures = [MultiMorphSig(1500 + i, 10, 20)],
                    };
            }),
        ];

        var mergeRecord = JsonSerializer.SerializeToElement(new
        {
            entry = mergedEntry,
            into = survivorEntry,
            msas = new Dictionary<string, string> { [mergedMsa] = survivorMsa },
            allomorphs = new Dictionary<string, string> { [mergedAllomorph] = survivorAllomorph },
            senses = new Dictionary<string, string>(),
        });

        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.AddTrial(database, located, forms, jobId: jobId, entryMerges: [mergeRecord]);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);

        foreach (var keepCase in new[] { false, true })
        {
            using var dirStream = new TempDirectory();
            using var dirLegacy = new TempDirectory();
            var format = keepCase ? "manifests:keep-case" : "manifests";

            var streamedOutcome = SubjectQueryCommand.Run(
                new SubjectQueryRequest(fixture.Project, "readings", "trial:" + jobId,
                    Out: dirStream.Path, Format: format, Force: true, In: "trial:" + jobId, Vs: "baseline"),
                TestActors.Person);
            Assert.True(streamedOutcome.Succeeded, streamedOutcome.Refusal?.Message);

            var legacyOutcome = TrialReadingDelta.ReadMeasured(fixture.Project, jobId,
                new ManifestOptions(AliasCreated: true, KeepCase: keepCase), false, true, patterns: false,
                measure =>
                {
                    var set = ReadingManifestSetWriter.Write(dirLegacy.Path, measure.Measured.Forms, measure.Receipt.JobId, measure.Aliases, keepCase);
                    return CommandOutcome<JsonObject>.Success(new JsonObject
                    {
                        ["counts"] = JsonSerializer.SerializeToNode(measure.Measured.Counts, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                        ["retiredSha"] = set.Manifests[0].Sha256,
                        ["addedSha"] = set.Manifests[1].Sha256,
                        ["remappedDigest"] = set.Remapped.Digest,
                        ["senseDigest"] = set.SenseChanges.Digest,
                        ["senseRows"] = set.SenseChanges.Rows,
                    });
                });
            Assert.True(legacyOutcome.Succeeded, legacyOutcome.Refusal?.Message);

            foreach (var file in new[] { ReadingManifestFormat.RetiredFile, ReadingManifestFormat.AddedFile, ReadingManifestFormat.RemappedFile, ReadingManifestFormat.SenseChangesFile })
            {
                var pStream = Path.Combine(dirStream.Path, file);
                var pLegacy = Path.Combine(dirLegacy.Path, file);
                Assert.Equal(File.Exists(pLegacy), File.Exists(pStream));
                if (File.Exists(pLegacy))
                    Assert.Equal(File.ReadAllText(pLegacy), File.ReadAllText(pStream));
            }

            var receipt = streamedOutcome.Value!;
            var legacy = legacyOutcome.Value!;
            Assert.Equal(legacy["counts"]!.ToJsonString(), receipt["counts"]!.ToJsonString());
            Assert.Equal(legacy["retiredSha"]!.GetValue<string>(), receipt["manifests"]![0]!["sha256"]!.GetValue<string>());
            Assert.Equal(legacy["addedSha"]!.GetValue<string>(), receipt["manifests"]![1]!["sha256"]!.GetValue<string>());
            Assert.Equal(legacy["remappedDigest"]!.GetValue<string>(), receipt["remapped"]!["digest"]!.GetValue<string>());
            Assert.Equal(legacy["senseDigest"]?.GetValue<string>(), receipt["senseChanges"]!["digest"]?.GetValue<string>());
            Assert.Equal(legacy["senseRows"]!.GetValue<long>(), receipt["senseChanges"]!["rows"]!.GetValue<long>());
        }
    }

    [Fact]
    public void RemappedExternalMergeSortMatchesInMemoryOrdinalOrderAndDigest()
    {
        using var dirSpilled = new TempDirectory();
        using var dirMemory = new TempDirectory();
        const string jobId = "job/00000000-0000-0000-0000-000000002343";
        // 140 unsorted rows at sortLimit=2 creates 70 spill runs, exercising multi-pass bounded fan-in (> 64).
        const int rowCount = 140;
        var forms = Enumerable.Range(0, rowCount).Select(i =>
        {
            var word = $"m{(i * 37) % rowCount:D3}";
            var oldSig = MultiMorphSig(600 + i, 10, 20);
            var newSig = MultiMorphSig(900 + i, 10, 21);
            return new ReadingDeltaForm(word, "case:" + word, 1, 1, [], [], new HashSet<string>(StringComparer.Ordinal), [])
            {
                EntryMergedPairs = [(oldSig, newSig, i + 1)],
                EntryMerged = i + 1,
            };
        }).ToArray();

        ReadingManifestSet spilled;
        using (var stream = new ReadingManifestSetStream(dirSpilled.Path, jobId, aliases: null, keepCase: false, remappedSortLimit: 2))
        {
            foreach (var form in forms.OrderBy(item => item.Word, StringComparer.Ordinal))
                stream.Add(form);
            spilled = stream.Commit();
        }
        var memory = ReadingManifestSetWriter.Write(dirMemory.Path,
            [.. forms.OrderBy(item => item.Word, StringComparer.Ordinal)], jobId, aliases: null, keepCase: false);

        var spilledBytes = File.ReadAllBytes(spilled.Remapped.Path);
        var memoryBytes = File.ReadAllBytes(memory.Remapped.Path);
        Assert.Equal(memoryBytes, spilledBytes);
        Assert.Equal(memory.Remapped.Rows, spilled.Remapped.Rows);
        Assert.Equal(memory.Remapped.Readings, spilled.Remapped.Readings);
        Assert.Equal(memory.Remapped.Digest, spilled.Remapped.Digest);
        Assert.DoesNotContain(Directory.GetFileSystemEntries(dirSpilled.Path), p => Path.GetFileName(p).StartsWith(".", StringComparison.Ordinal));
    }

    [Fact]
    public void SameWritingSystemApprovedCaseVariantCoversUndispatchedSpelling()
    {
        using var fixture = new ReviewAcceptanceFixture();
        File.WriteAllText(Path.ChangeExtension(fixture.Project, ".motif.toml"),
            "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(fixture.Project)!, "gold.jsonl"),
            [
                "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
                "{\"caseId\":\"case-alpha\",\"word\":\"alpha\",\"writingSystemId\":\"ws1\",\"source\":{\"citation\":\"Gold list\"},\"expectationRefs\":[]}",
            ]);

        const string sameWsJob = "job/00000000-0000-0000-0000-000000002344";
        const string crossWsJob = "job/00000000-0000-0000-0000-000000002345";
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.AddTrial(database, located,
                [
                    new("Alpha", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(801, 10, 20)], AfterSignatures = [MultiMorphSig(801, 10, 20)] },
                    new("alpha", [], [], WritingSystemId: "ws1", Dispatched: false),
                ], jobId: sameWsJob);
            ProposalCompareExports.AddTrial(database, located,
                [
                    new("Alpha", [], [], WritingSystemId: "ws1") { BeforeSignatures = [MultiMorphSig(802, 10, 20)], AfterSignatures = [MultiMorphSig(802, 10, 20)] },
                    new("alpha", [], [], WritingSystemId: "ws2", Dispatched: false),
                ], jobId: crossWsJob);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);

        // Same-WS case variant covers the undispatched spelling under keepCase=false, matching Measure.
        using var sameDir = new TempDirectory();
        var sameStreamed = SubjectQueryCommand.Run(
            new SubjectQueryRequest(fixture.Project, "readings", "trial:" + sameWsJob,
                Out: sameDir.Path, Format: "manifests", Force: true, In: "trial:" + sameWsJob, Vs: "baseline"),
            TestActors.Person);
        var sameMeasure = TrialReadingDelta.ReadMeasured(fixture.Project, sameWsJob,
            new ManifestOptions(AliasCreated: true, KeepCase: false), false, true, patterns: false,
            measure => CommandOutcome<JsonObject>.Success(new JsonObject { ["unmeasured"] = measure.Measured.Unmeasured.Count }));
        Assert.True(sameMeasure.Succeeded, sameMeasure.Refusal?.Message);
        Assert.Equal(0, sameMeasure.Value!["unmeasured"]!.GetValue<int>());
        Assert.True(sameStreamed.Succeeded, sameStreamed.Refusal?.Message);
        Assert.Equal(0, sameStreamed.Value!["counts"]!["unmeasured"]!.GetValue<long>());

        // Cross-WS undispatched approved spelling must stay unmeasured, matching Measure.
        using var crossDir = new TempDirectory();
        var crossStreamed = SubjectQueryCommand.Run(
            new SubjectQueryRequest(fixture.Project, "readings", "trial:" + crossWsJob,
                Out: crossDir.Path, Format: "manifests", Force: true, In: "trial:" + crossWsJob, Vs: "baseline"),
            TestActors.Person);
        var crossMeasure = TrialReadingDelta.ReadMeasured(fixture.Project, crossWsJob,
            new ManifestOptions(AliasCreated: true, KeepCase: false), false, true, patterns: false,
            measure => CommandOutcome<JsonObject>.Success(new JsonObject { ["unmeasured"] = measure.Measured.Unmeasured.Count }));
        Assert.True(crossMeasure.Succeeded, crossMeasure.Refusal?.Message);
        Assert.Equal(1, crossMeasure.Value!["unmeasured"]!.GetValue<int>());
        Assert.False(crossStreamed.Succeeded);
        Assert.Equal(RefusalCodes.TrialCheckIncomplete, crossStreamed.Refusal!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(crossDir.Path));
    }

    [Fact]
    public void EmptyDeltaAndUnmeasuredRefusalLeaveCleanOutputDirectory()
    {
        using var fixture = new ReviewAcceptanceFixture();
        const string emptyJob = "job/00000000-0000-0000-0000-000000002346";
        const string incompleteJob = "job/00000000-0000-0000-0000-000000002347";
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.AddTrial(database, located, [], jobId: emptyJob);
            ProposalCompareExports.AddTrial(database, located,
                [new("unfinished", [], [], WritingSystemId: "ws1", Complete: false) { BeforeSignatures = [MultiMorphSig(803, 10, 20)], AfterSignatures = [] }],
                jobId: incompleteJob);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);

        using var emptyDir = new TempDirectory();
        var emptyOutcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(fixture.Project, "readings", "trial:" + emptyJob,
                Out: emptyDir.Path, Format: "manifests", Force: true, In: "trial:" + emptyJob, Vs: "baseline"),
            TestActors.Person);
        Assert.True(emptyOutcome.Succeeded, emptyOutcome.Refusal?.Message);
        Assert.Equal(0, emptyOutcome.Value!["counts"]!["measured"]!.GetValue<long>());
        Assert.Equal(0, emptyOutcome.Value["manifests"]![0]!["rows"]!.GetValue<long>());
        Assert.Equal(0, emptyOutcome.Value["manifests"]![1]!["rows"]!.GetValue<long>());
        Assert.Equal(0, emptyOutcome.Value["remapped"]!["rows"]!.GetValue<long>());
        Assert.Equal(0, emptyOutcome.Value["senseChanges"]!["rows"]!.GetValue<long>());
        Assert.True(File.Exists(Path.Combine(emptyDir.Path, ReadingManifestFormat.RetiredFile)));
        Assert.True(File.Exists(Path.Combine(emptyDir.Path, ReadingManifestFormat.AddedFile)));
        Assert.True(File.Exists(Path.Combine(emptyDir.Path, ReadingManifestFormat.RemappedFile)));
        Assert.False(File.Exists(Path.Combine(emptyDir.Path, ReadingManifestFormat.SenseChangesFile)));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(emptyDir.Path), p => Path.GetFileName(p).StartsWith(".", StringComparison.Ordinal));

        using var refusedDir = new TempDirectory();
        var sentinel = Path.Combine(refusedDir.Path, ReadingManifestFormat.RetiredFile);
        File.WriteAllText(sentinel, "keep-me\n");
        var refusedOutcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(fixture.Project, "readings", "trial:" + incompleteJob,
                Out: refusedDir.Path, Format: "manifests", Force: true, In: "trial:" + incompleteJob, Vs: "baseline"),
            TestActors.Person);
        Assert.False(refusedOutcome.Succeeded);
        Assert.Equal(RefusalCodes.TrialCheckIncomplete, refusedOutcome.Refusal!.Code);
        Assert.Equal("keep-me\n", File.ReadAllText(sentinel));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(refusedDir.Path), p => Path.GetFileName(p).StartsWith(".", StringComparison.Ordinal));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = MachineScope.UniqueScratch("motif-2341-");
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }
}
