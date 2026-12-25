using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialEvidenceReaderTests
{
    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ReadingSignature Sig(int number) => new([new ReadingMorpheme(Id(number), Id(900001), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, true, null, [])]);

    private static ParseAnalysis AnalysisOf(ReadingSignature signature, ReadingAcceptance acceptance = ReadingAcceptance.LexiconBacked) =>
        new(signature.Morphemes.Select(m => new ParseMorph(
            CanonicalId.Parse(m.AllomorphId!).ToGuid().ToString("D"),
            CanonicalId.Parse(m.MsaId!).ToGuid().ToString("D"), null, null)).ToArray())
        { Signature = signature, MorphemeAcceptance = Enumerable.Repeat(acceptance, signature.Morphemes.Length).ToArray() };

    private static AssessedWord Word(string word, string outcome, ParseAnalysis[] analyses,
        bool invalidShape = false, bool capped = false, string? lowercaseOf = null, int evidenceElapsedMs = 0) =>
        new(word, outcome, [], 5)
        {
            LowercaseOf = lowercaseOf,
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, evidenceElapsedMs, capped, false,
                invalidShape, analyses, []) { SchemaVersion = ParseMorphEvidence.SchemaVersion },
        };

    private static ReviewPlannedCase Case(string key, string word, string? ws = "ws") =>
        new(key, word, word, ws, null, [], []);

    private static FrozenReviewInputs Inputs(string scope, params ReviewPlannedCase[] cases) =>
        new("proj", "prop", scope, "manifest", null, [], [], cases);

    private static TrialReadingDelta.TrialHandle Handle(string jobId, string reportId, string[] beforeIds, string[] afterIds,
        int totalSubmitted) =>
        new(jobId, reportId, "digest-1", "rev-1", new ReviewReportProvenance(
            "base-sem", null, null, beforeIds, afterIds, totalSubmitted, totalSubmitted, 0, 0)
        { ComparisonComplete = true, ProposalRevision = "rev-1" });

    private static TrialReadingDelta.MeasureInputs EmptyInputs(TrialJobInput? input = null) =>
        new([], null, new TrialReadingDelta.JobFacts([], [], null, [], []), input, null, EntryMergeMap.Empty);

    private static string DeltaJson(TrialReadingDelta.Measured measured) =>
        JsonSerializer.Serialize(new
        {
            measured.Counts,
            measured.Unmeasured,
            Limitations = measured.Limitations.ToArray(),
            Forms = measured.Forms.Select(f => new { f.Word, f.CaseKey, f.BeforeCount, f.AfterCount, Classes = f.Classes.Order(StringComparer.Ordinal).ToArray() }),
        }, ReviewJson.Options);

    [Fact]
    public void InMemoryMeasure_FastPathSkipsUnchangedAndMatchesFullDecode()
    {
        var s1 = Sig(1);
        var s2 = Sig(2);
        var s3 = Sig(3);
        var same = Word("same", "analysed", [AnalysisOf(s1)]);
        var whole = Word("whole", "analysed", [AnalysisOf(s1)], evidenceElapsedMs: -1);
        var before = new[]
        {
            same,
            whole,
            Word("lost", "analysed", [AnalysisOf(s1)]),
            Word("gained", "no-analysis", []),
            Word("changed", "analysed", [AnalysisOf(s1)]),
            Word("doubled", "analysed", [AnalysisOf(s1)]),
            Word("rejected", "skipped", [], invalidShape: true),
            Word("unfinished", "analysed", [AnalysisOf(s1)]),
            Word("unid", "analysed", [AnalysisOf(s1, ReadingAcceptance.Unresolved)]),
            Word("Cap", "no-analysis", []),
            Word("cap", "analysed", [AnalysisOf(s1)], lowercaseOf: "Cap"),
        };
        var after = new[]
        {
            same,
            whole,
            Word("lost", "no-analysis", []),
            Word("gained", "analysed", [AnalysisOf(s2)]),
            Word("changed", "analysed", [AnalysisOf(s2)]),
            Word("doubled", "analysed", [AnalysisOf(s1), AnalysisOf(s3)]),
            Word("rejected", "skipped", [], invalidShape: true),
            Word("unfinished", "capped", [], capped: true),
            Word("unid", "analysed", [AnalysisOf(s1, ReadingAcceptance.Unresolved)]),
            Word("Cap", "no-analysis", []),
            Word("cap", "analysed", [AnalysisOf(s1)], lowercaseOf: "Cap"),
        };
        var cases = before.Where(w => w.Word != "cap").Select((w, i) => new TrialReportCaseRow($"c{i}", w.Word, "ws", false)).ToArray();

        InMemoryTrialEvidenceReader Build(bool supportsRaw) => new InMemoryTrialEvidenceReader { SupportsRawRows = supportsRaw }
            .AddPartition(TrialEvidenceSide.Before, "ws", "b1", before, layerId: 1)
            .AddPartition(TrialEvidenceSide.After, "ws", "a1", after, layerId: 2)
            .AddLowercase(TrialEvidenceSide.Before, "ws", "Cap", "cap")
            .AddLowercase(TrialEvidenceSide.After, "ws", "Cap", "cap")
            .AddReportCases(cases);

        var fastReader = Build(supportsRaw: true);
        var fullReader = Build(supportsRaw: false);
        var handle = Handle("job-1", "rep-1", ["b1"], ["a1"], cases.Length);

        var fast = TrialReadingDelta.Measure(fastReader, handle, EmptyInputs(), new ManifestOptions(AliasCreated: false));
        var full = TrialReadingDelta.Measure(fullReader, handle, EmptyInputs(), new ManifestOptions(AliasCreated: false));

        Assert.Equal(DeltaJson(full), DeltaJson(fast));
        Assert.True(fastReader.RawRowLoadCount > 0);
        Assert.DoesNotContain(fastReader.DecodedWordForms, static f => f == "same");
        Assert.DoesNotContain(fastReader.DecodedWordForms, static f => f == "rejected");
        Assert.Contains("whole", fastReader.DecodedWordForms);
        Assert.Contains("lost", fastReader.DecodedWordForms);
        Assert.Contains("gained", fastReader.DecodedWordForms);
        Assert.Contains("changed", fastReader.DecodedWordForms);
        Assert.Contains("doubled", fastReader.DecodedWordForms);
        Assert.Equal(1, fast.Counts.Lost);
        Assert.Equal(1, fast.Counts.Gained);
        Assert.Equal(1, fast.Counts.Changed);
        Assert.Equal(1, fast.Counts.Doubled);
        Assert.Equal(["unfinished", "unid", "whole"], fast.Unmeasured.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void InMemoryMeasure_MultiWsSharedSpellingAndPartialBefore()
    {
        var s1 = Sig(1);
        var s2 = Sig(2);
        var reference = new ReviewInputReference(new string('a', 64));
        var planned = Inputs("scope-1", Case("c1", "shared", "ws1"), Case("c2", "shared", "ws2"), Case("c3", "partial", "ws1"));
        var input = new TrialJobInput("{}", null, ReviewInputs: reference);
        var reader = new InMemoryTrialEvidenceReader()
            .AddPartition(TrialEvidenceSide.Before, "ws1", "b1", [Word("shared", "analysed", [AnalysisOf(s1)])])
            .AddPartition(TrialEvidenceSide.Before, "ws2", "b2", [Word("shared", "analysed", [AnalysisOf(s1)]), Word("onlyws1", "analysed", [AnalysisOf(s1)])])
            .AddPartition(TrialEvidenceSide.After, "ws1", "a1", [Word("shared", "analysed", [AnalysisOf(s2)]), Word("partial", "no-analysis", [])])
            .AddPartition(TrialEvidenceSide.After, "ws2", "a2", [Word("shared", "analysed", [AnalysisOf(s1)])])
            .AddBeforePartial("c3", new TrialReviewObservation("c3", "partial", "analysed", Word("partial", "analysed", [AnalysisOf(s1)]).Morphology))
            .AddArtifact(reference, new ReviewInputArtifact(planned, new Dictionary<string, byte[]>()))
            .AddReportCases([new("c1", "shared", "ws1", false), new("c2", "shared", "ws2", false), new("c3", "partial", "ws1", false)]);

        var measured = TrialReadingDelta.Measure(reader, Handle("job-2", "rep-2", ["b1", "b2"], ["a1", "a2"], 3),
            EmptyInputs(input), new ManifestOptions(AliasCreated: false));

        Assert.Equal(2, measured.Forms.Count);
        Assert.Contains(measured.Forms, f => f.Word == "partial" && f.Classes.Contains(ReadingDeltaClasses.Lost));
        Assert.Contains(measured.Forms, f => f.Word == "shared" && f.Classes.Contains(ReadingDeltaClasses.Changed));
        Assert.DoesNotContain(measured.Forms, f => f.Word == "onlyws1");
    }

    [Fact]
    public void InMemoryWitnessReader_ProjectsPagesAndVerifiesChains()
    {
        var s1 = Sig(1);
        var s2 = Sig(2);
        var cases = new[] { Case("c1", "kept"), Case("c2", "lost"), Case("c3", "missingBefore"), Case("c4", "Cap") };
        var artifact = new ReviewInputArtifact(Inputs("scope-w", cases), new Dictionary<string, byte[]>());
        var provenance = Handle("job-w", "rep-w", ["b1"], ["a1"], cases.Length).Provenance;
        var evidence = new InMemoryTrialEvidenceReader()
            .AddPartition(TrialEvidenceSide.Before, "ws", "b1", [
                Word("kept", "analysed", [AnalysisOf(s1)]),
                Word("lost", "analysed", [AnalysisOf(s1)]),
                Word("Cap", "no-analysis", []),
                Word("cap", "analysed", [AnalysisOf(s1)], lowercaseOf: "Cap"),
            ])
            .AddPartition(TrialEvidenceSide.After, "ws", "a1", [
                Word("kept", "analysed", [AnalysisOf(s1)]),
                Word("lost", "no-analysis", []),
                Word("missingBefore", "analysed", [AnalysisOf(s2)]),
                Word("Cap", "no-analysis", []),
                Word("cap", "no-analysis", [], lowercaseOf: "Cap"),
            ])
            .AddLowercase(TrialEvidenceSide.Before, "ws", "Cap", "cap")
            .AddLowercase(TrialEvidenceSide.After, "ws", "Cap", "cap");

        var reader = TrialWitnessReader.Open(evidence, artifact, provenance, "job-w", "rep-w", "dig-w");
        var page1 = reader.ReadPage(0, 2);
        var page2 = reader.ReadPage(2, 2);

        Assert.Equal("2", page1.NextCursor);
        Assert.Null(page2.NextCursor);
        Assert.Equal(page1.EvidenceDigest, page2.EvidenceDigest);
        Assert.Equal(TrialWitnessStatus.Accepted, page1.Words[0].Status);
        Assert.Equal(TrialWitnessStatus.Lost, page1.Words[1].Status);
        Assert.Single(page1.Words[1].ExpandedForms[0].LostReadingIds);
        Assert.Equal(TrialWitnessStatus.Partial, page2.Words[0].Status);
        Assert.Equal(TrialWitnessStatus.Lost, page2.Words[1].Status);
        Assert.Equal(2, page2.Words[1].ExpandedForms.Count);

        evidence.MarkUnavailable("b1");
        Assert.Throws<KeyNotFoundException>(() =>
            TrialWitnessReader.Open(evidence, artifact, provenance, "job-w", "rep-w", "dig-w"));
    }

    [Fact]
    public void StoreAndInMemoryReaders_ProduceIdenticalDeltaAndWitnessPages()
    {
        using var fixture = new SqliteProjectFixture();
        var s1 = Sig(1);
        var s2 = Sig(2);
        var forms = new[]
        {
            new ProposalCompareExports.FormSpec("same", [], [], "ws") { Rows = (Word("same", "analysed", [AnalysisOf(s1)]), Word("same", "analysed", [AnalysisOf(s1)])) },
            new ProposalCompareExports.FormSpec("lost", [], [], "ws") { Rows = (Word("lost", "analysed", [AnalysisOf(s1)]), Word("lost", "no-analysis", [])) },
            new ProposalCompareExports.FormSpec("gained", [], [], "ws") { Rows = (Word("gained", "no-analysis", []), Word("gained", "analysed", [AnalysisOf(s2)])) },
            new ProposalCompareExports.FormSpec("rej", [], [], "ws") { Rows = (Word("rej", "skipped", [], invalidShape: true), Word("rej", "skipped", [], invalidShape: true)) },
        };

        var check = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            var proposalId = ProposalCompareExports.AddTrial(database, located, forms);
            var job = Trials.JobsFor(database, located, CanonicalId.Parse(proposalId)).Single();
            var (reportId, manifestDigest) = new ReviewReportRepository(database).ReadLatestForTrial(job.JobId)!.Value;
            var manifest = new ReviewReportRepository(database).ReadManifest(new ReviewReportId(reportId))!;
            var input = TrialJobInput.Parse(job.InputJson);
            var completion = TrialJobHandler.TryParseCompletionReview(job.ResultJson!);
            var storeReader = StoreTrialEvidenceReader.Open(database, reportId, input, completion, manifest.Provenance!);
            var artifact = storeReader.ReadInputArtifact(input.ReviewInputs!)!;

            var memory = new InMemoryTrialEvidenceReader { HoldsSparseDetail = storeReader.HoldsSparseDetail }
                .AddArtifact(input.ReviewInputs!, artifact);
            foreach (var (ws, ids) in storeReader.BeforePartitions)
                foreach (var id in ids)
                    memory.AddPartition(TrialEvidenceSide.Before, ws, id,
                        new AssessmentRepository(database).GetForTrialBefore(id).Words ?? [], ownDelta: storeReader.ReadOwnDeltaWords(id));
            foreach (var (ws, ids) in storeReader.AfterPartitions)
                foreach (var id in ids)
                    memory.AddPartition(TrialEvidenceSide.After, ws, id,
                        new AssessmentRepository(database).GetForTrialBefore(id).Words ?? [], ownDelta: storeReader.ReadOwnDeltaWords(id));
            var cases = new List<TrialReportCaseRow>();
            storeReader.ReadReportCases(cases.Add);
            memory.AddReportCases(cases);

            var handle = Handle(job.JobId, reportId,
                [.. manifest.Provenance!.BeforeAssessmentIds], [.. manifest.Provenance.AfterAssessmentIds],
                manifest.Provenance.TotalSubmitted);
            var storeDelta = TrialReadingDelta.Measure(storeReader, handle, EmptyInputs(input), new ManifestOptions(AliasCreated: false));
            var memDelta = TrialReadingDelta.Measure(memory, handle, EmptyInputs(input), new ManifestOptions(AliasCreated: false));
            Assert.Equal(DeltaJson(storeDelta), DeltaJson(memDelta));

            var storeWitness = TrialWitnessReader.TryOpen(database, job.JobId, reportId, manifestDigest)!;
            var memWitness = TrialWitnessReader.Open(memory, artifact, manifest.Provenance, job.JobId, reportId, manifestDigest);
            Assert.Equal(
                JsonSerializer.Serialize(storeWitness.ReadPage(0, 10), ReviewJson.Options),
                JsonSerializer.Serialize(memWitness.ReadPage(0, 10), ReviewJson.Options));
            return CommandOutcome<string>.Success("");
        });
        Assert.True(check.Succeeded, check.Refusal?.Message);
    }

    [Fact]
    public void MissingReviewBeforeSidecar_ReportsWitnessListIncompleteNotOutUnwritable()
    {
        using var fixture = new SqliteProjectFixture();
        var s1 = Sig(1);
        var forms = new[]
        {
            new ProposalCompareExports.FormSpec("kept", [], [], "ws")
                { Rows = (Word("kept", "analysed", [AnalysisOf(s1)]), Word("kept", "analysed", [AnalysisOf(s1)])) },
        };
        string proposalId = "";
        string jobId = "";
        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposalId = ProposalCompareExports.AddTrial(database, located, forms);
            var job = Trials.JobsFor(database, located, CanonicalId.Parse(proposalId)).Single();
            jobId = job.JobId;
            var updated = JsonSerializer.Serialize(TrialJobInput.Parse(job.InputJson) with { ReviewBeforePartial = new string('b', 64) }, MotifJson.CreateOptions());
            using var connection = database.OpenConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE JobPayloads SET InputJson = $json WHERE JobId = $id;";
            cmd.Parameters.AddWithValue("$json", updated);
            cmd.Parameters.AddWithValue("$id", jobId);
            cmd.ExecuteNonQuery();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var outPath = Path.Combine(Path.GetDirectoryName(fixture.Project)!, "rows.jsonl");
        var outcome = TrialReportRowsExport.Write(fixture.Project,
            new ReviewReadRequest("project", proposalId, jobId, null),
            outPath, new TrialRowsSelection(Report: false, Rows: true), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.TrialWitnessListIncomplete, outcome.Refusal!.Code);
        Assert.False(File.Exists(outPath));
    }

    [Fact]
    public void InMemoryReader_ReadOwnIncompleteWordsIncludesFlaggedWords()
    {
        var reader = new InMemoryTrialEvidenceReader()
            .AddPartition(TrialEvidenceSide.After, "ws", "a1", [
                Word("flagged", "analysed", [AnalysisOf(Sig(1))]) with { IsIncomplete = true },
                Word("complete", "analysed", [AnalysisOf(Sig(1))]),
            ], incomplete: ["listed"]);

        Assert.Equal(["flagged", "listed"], reader.ReadOwnIncompleteWords("a1").Order(StringComparer.Ordinal));

        var scoped = new InMemoryTrialEvidenceReader()
            .AddPartition(TrialEvidenceSide.After, "ws", "a2", [
                Word("flagged", "analysed", [AnalysisOf(Sig(1))]) with { IsIncomplete = true },
                Word("other", "analysed", [AnalysisOf(Sig(1))]) with { IsIncomplete = true },
            ], ownDelta: new AssessmentRepository.OwnDeltaWords("base", ["other"], []));

        Assert.Equal(["other"], scoped.ReadOwnIncompleteWords("a2"));
    }
}
