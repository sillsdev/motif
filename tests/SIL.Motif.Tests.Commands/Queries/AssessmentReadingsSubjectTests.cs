using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Covers <c>query readings --in assessment:&lt;id&gt;</c> over stored Assessments without invoking a parser.</summary>
public sealed class AssessmentReadingsSubjectTests : IDisposable
{
    private const string ProductVersion = "1.0";
    private const string GrammarSha = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly string _root = MachineScope.UniqueScratch("motif-assessment-readings-");
    private readonly string _project;

    public AssessmentReadingsSubjectTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "sample.fwdata");
        File.WriteAllText(_project, "<languageproject/>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string Id(string seed) => CanonicalId.FromGuid(Guid.Parse(seed)).Value;

    private static ReadingSignature SignedReading(string entryGuid, string senseGuid, string msaGuid, string formGuid, bool isStem = true) =>
        new([new ReadingMorpheme(
            EntryId: Id(entryGuid),
            SenseId: Id(senseGuid),
            SenseCandidates: [],
            SenseStatus: ReadingSenseStatus.Resolved,
            MsaId: Id(msaGuid),
            AllomorphId: Id(formGuid),
            InflectionTypeId: null,
            IsStem: isStem,
            Derivation: null,
            FeatureValues: [])]);

    private static AssessedWord SignedWord(string word, params ReadingSignature[] signatures)
    {
        var analyses = signatures.Select(sig => new ParseAnalysis(
            [.. sig.Morphemes.Select(m => new ParseMorph(
                CanonicalId.Parse(m.AllomorphId!).ToGuid().ToString("D"),
                CanonicalId.Parse(m.MsaId!).ToGuid().ToString("D"),
                null, null))])
        {
            Signature = sig,
        }).ToArray();
        var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 1, false, false, false, analyses, []);
        return new AssessedWord(word, analyses.Length > 0 ? "analysed" : "no-analysis", []) { Morphology = evidence };
    }

    private string RecordAssessment(string kind, AssessedWord[] assessedWords, string[]? selected = null, string? scopeJson = null, string? baseAssessmentId = null)
    {
        var selection = Selection.Create("test", selected ?? assessedWords.Select(w => w.Word).ToArray());
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        var result = ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, _) =>
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                AssessmentId: assessmentId,
                ProposalId: null,
                ProposalIntentDigest: null,
                Assessor: "pangloss",
                Kind: kind,
                ScopeJson: scopeJson ?? """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                ScopeDigest: "sha256:" + new string('a', 64),
                Subject: new AssessmentSubject.Words(selection, "none", "1"),
                BaselineToken: JsonSerializer.Serialize(
                    new BaselineToken("project-1", "sha256:" + new string('a', 64), "1", "2026-09-05T11:02:00Z", "sha256:" + new string('b', 64)),
                    SIL.Motif.Contract.MotifJson.CreateOptions()),
                OutcomeDigest: "sha256:" + new string('b', 64),
                SemanticDigest: "sha256:" + new string('c', 64),
                GrammarSourceSha256: GrammarSha,
                ModelFingerprint: "model",
                Pipeline: "pipeline",
                DiagnosticCount: 0,
                Material: new AssessmentRecordMaterial.Words(assessedWords))
            {
                BaseAssessmentId = baseAssessmentId,
            });
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return assessmentId;
    }

    private string StorePath() =>
        ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(_project, Path.GetFileNameWithoutExtension(_project)));

    private SubjectQueryRequest Request(string assessmentId, string? where = null, string? select = null,
        string? group = null, string? at = null, string? vs = null, bool foldCase = false,
        string? output = null, string? format = null) =>
        new(_project, "readings", at, where, select, group, FoldCase: foldCase, Out: output, Format: format,
            In: "assessment:" + assessmentId, Vs: vs);

    [Fact]
    public void SignedAssessmentReadings_MatchTrialReadingSignatureShapeWithoutRunningParser()
    {
        var sig1 = SignedReading(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444");
        var sig2 = SignedReading(
            "55555555-5555-5555-5555-555555555555",
            "66666666-6666-6666-6666-666666666666",
            "77777777-7777-7777-7777-777777777777",
            "88888888-8888-8888-8888-888888888888");
        var assessmentId = RecordAssessment("Coverage",
        [
            SignedWord("alpha", sig1, sig2),
            SignedWord("beta"),
        ]);

        var outcome = SubjectQueryCommand.Run(
            Request(assessmentId, select: "word,case,side,bucket,signature,count,change,mechanism,sense-before,sense-after,change-id,group,morph,entry"),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var answer = outcome.Value!;
        Assert.Equal("readings", answer["subject"]!.GetValue<string>());
        Assert.Equal("assessment:" + assessmentId, answer["in"]!.GetValue<string>());
        Assert.Equal("assessment:" + assessmentId, answer["at"]!.GetValue<string>());
        Assert.Equal(assessmentId, answer["assessmentId"]!.GetValue<string>());
        Assert.Equal("Coverage", answer["assessmentKind"]!.GetValue<string>());
        Assert.Equal(2, answer["total"]!.GetValue<int>());
        Assert.Equal(2, answer["counts"]!["words"]!.GetValue<long>());
        Assert.Equal(2, answer["counts"]!["scannedWords"]!.GetValue<long>());
        Assert.Equal(1, answer["counts"]!["wordsWithReadings"]!.GetValue<long>());
        Assert.Equal(2, answer["counts"]!["readings"]!.GetValue<long>());
        Assert.Empty(answer["limitations"]!.AsArray());

        var rows = answer["rows"]!.AsArray();
        var first = rows[0]!.AsObject();
        Assert.Equal("alpha", first["word"]!.GetValue<string>());
        Assert.Null(first["case"]);
        Assert.Null(first["side"]);
        Assert.Null(first["bucket"]);
        Assert.Null(first["mechanism"]);
        Assert.Null(first["senseBefore"]);
        Assert.Null(first["senseAfter"]);
        Assert.Null(first["changeId"]);
        Assert.Null(first["group"]);
        Assert.Empty(first["change"]!.AsArray());
        Assert.Equal(1, first["count"]!.GetValue<long>());
        Assert.Equal(ReadingManifestFormat.ToElement(sig1).GetRawText(), first["signature"]!.ToJsonString());
        Assert.Equal([sig1.EntryId!], first["morph"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal([sig1.EntryId!], first["entry"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void WhereWordFilter_MatchesNfcAndCaseFolding_AndOnlyDecodesMatchingRows()
    {
        var sig = SignedReading(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444");
        var words = new[]
        {
            SignedWord("Caf\u00e9", sig),
            SignedWord("other", sig),
        };
        var assessmentId = RecordAssessment("Coverage", words);

        // Corrupt an unrelated word so decoding it would fail with InvalidDataException.
        using (var connection = new SqliteConnection($"Data Source={StorePath()};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE WordResults SET ExtraJson = '{bad' WHERE Word = 'other';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var nfc = SubjectQueryCommand.Run(Request(assessmentId, where: "word is Cafe\u0301"), TestActors.Person);
        Assert.True(nfc.Succeeded, nfc.Refusal?.Message);
        Assert.Equal(1, nfc.Value!["total"]!.GetValue<int>());
        Assert.Equal(2, nfc.Value["counts"]!["words"]!.GetValue<long>());
        Assert.Equal(1, nfc.Value["counts"]!["scannedWords"]!.GetValue<long>());
        Assert.Equal("Caf\u00e9", nfc.Value["rows"]![0]!["word"]!.GetValue<string>());

        var folded = SubjectQueryCommand.Run(Request(assessmentId, where: "word is caf\u00e9", foldCase: true), TestActors.Person);
        Assert.True(folded.Succeeded, folded.Refusal?.Message);
        Assert.Equal(1, folded.Value!["total"]!.GetValue<int>());
        Assert.Equal("Caf\u00e9", folded.Value["rows"]![0]!["word"]!.GetValue<string>());

        // Querying all words decodes the corrupted row and returns invalid-evidence.
        var whole = SubjectQueryCommand.Run(Request(assessmentId), TestActors.Person);
        Assert.False(whole.Succeeded);
        Assert.Equal(RefusalCodes.AssessmentInvalidEvidence, whole.Refusal!.Code);
        Assert.Contains(assessmentId, whole.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsignedAssessmentReadings_ReturnMorphShapeAndNoteLimitation()
    {
        var assessmentId = RecordAssessment("Correctness",
        [
            CorrectnessFixture.Word("alpha", true),
        ]);

        var outcome = SubjectQueryCommand.Run(Request(assessmentId, where: "word is alpha", select: "word,signature,entry,morph"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, outcome.Value!["total"]!.GetValue<int>());
        var row = outcome.Value["rows"]![0]!.AsObject();
        var morph = row["signature"]![0]!.AsObject();
        Assert.Equal(Id("11111111-1111-1111-1111-111111111111"), morph["allomorphId"]!.GetValue<string>());
        Assert.Equal(Id("22222222-2222-2222-2222-222222222222"), morph["msaId"]!.GetValue<string>());
        Assert.Null(morph["entryId"]);
        Assert.Empty(row["entry"]!.AsArray());
        Assert.Contains(outcome.Value["limitations"]!.AsArray(), item =>
            item!.GetValue<string>().Contains("lacked a complete canonical signature", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingWordMorphology_IsCountedInCountsAndLimitations()
    {
        var sig = SignedReading(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444");
        var assessmentId = RecordAssessment("Coverage",
        [
            SignedWord("present", sig),
            new AssessedWord("nomorph", "skipped", []),
        ]);

        var outcome = SubjectQueryCommand.Run(Request(assessmentId), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, outcome.Value!["total"]!.GetValue<int>());
        Assert.Equal(1, outcome.Value["counts"]!["withoutMorphology"]!.GetValue<long>());
        Assert.Contains(outcome.Value["limitations"]!.AsArray(), item =>
            item!.GetValue<string>().Contains("no stored morphology evidence", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingStoreAndMissingAssessment_RefuseWithoutCreatingStore()
    {
        var missingId = CanonicalId.Mint("assessment/").Value;
        var noStore = SubjectQueryCommand.Run(Request(missingId), TestActors.Person);
        Assert.False(noStore.Succeeded);
        Assert.Equal(RefusalCodes.AssessAssessmentNotFound, noStore.Refusal!.Code);
        Assert.False(File.Exists(StorePath()));

        _ = RecordAssessment("Coverage", [SignedWord("alpha")]);
        var missing = SubjectQueryCommand.Run(Request(missingId), TestActors.Person);
        Assert.False(missing.Succeeded);
        Assert.Equal(RefusalCodes.AssessAssessmentNotFound, missing.Refusal!.Code);
        Assert.Equal(missingId, missing.Refusal.Facts["assessmentId"]);
    }

    [Fact]
    public void MissingHeaderPayload_RefusesAsInvalidEvidence()
    {
        var largeSelection = Enumerable.Range(0, 1000).Select(i => $"word{i}").ToArray();
        var assessmentId = RecordAssessment("Coverage", [SignedWord("word0")], selected: largeSelection);

        using (var connection = new SqliteConnection($"Data Source={StorePath()};Pooling=False"))
        {
            connection.Open();
            using var disableFk = connection.CreateCommand();
            disableFk.CommandText = "PRAGMA foreign_keys = OFF;";
            disableFk.ExecuteNonQuery();
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM AssessmentWordPayloads;";
            Assert.True(delete.ExecuteNonQuery() > 0);
        }

        var outcome = SubjectQueryCommand.Run(Request(assessmentId), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.AssessmentInvalidEvidence, outcome.Refusal!.Code);
        Assert.Contains("missing or invalid", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(assessmentId, outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupAndOutJsonl_WorkOverAssessmentReadings()
    {
        var sig1 = SignedReading(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444");
        var sig2 = SignedReading(
            "55555555-5555-5555-5555-555555555555",
            "66666666-6666-6666-6666-666666666666",
            "77777777-7777-7777-7777-777777777777",
            "88888888-8888-8888-8888-888888888888");
        var assessmentId = RecordAssessment("Coverage",
        [
            SignedWord("a", sig1),
            SignedWord("b", sig1, sig2),
        ]);

        var grouped = SubjectQueryCommand.Run(Request(assessmentId, group: "entry"), TestActors.Person);
        Assert.True(grouped.Succeeded, grouped.Refusal?.Message);
        var counts = grouped.Value!["groups"]!.AsArray()
            .ToDictionary(g => g!["entry"]!.GetValue<string>(), g => g!["count"]!.GetValue<int>());
        Assert.Equal(2, counts[sig1.EntryId!]);
        Assert.Equal(1, counts[sig2.EntryId!]);

        var outFile = Path.Combine(_root, "readings.jsonl");
        var written = SubjectQueryCommand.Run(
            Request(assessmentId, select: "word,entry", output: outFile, format: "jsonl"),
            TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Equal(3, File.ReadAllLines(outFile).Length);
    }

    [Fact]
    public void UnsupportedFlagsAndColumns_AreRefusedClearly()
    {
        var assessmentId = RecordAssessment("Coverage", [SignedWord("alpha")]);

        var withVs = SubjectQueryCommand.Run(Request(assessmentId, vs: "baseline"), TestActors.Person);
        Assert.False(withVs.Succeeded);
        Assert.Contains("--vs", withVs.Refusal!.Message, StringComparison.Ordinal);

        var mismatchedAt = SubjectQueryCommand.Run(Request(assessmentId, at: "assessment:other"), TestActors.Person);
        Assert.False(mismatchedAt.Succeeded);
        Assert.Equal("at", mismatchedAt.Refusal!.Facts["argument"]);

        var withGuide = SubjectQueryCommand.Run(Request(assessmentId, select: "word,guide"), TestActors.Person);
        Assert.False(withGuide.Succeeded);
        Assert.Contains("guide", withGuide.Refusal!.Message, StringComparison.Ordinal);

        var withPattern = SubjectQueryCommand.Run(Request(assessmentId, select: "word,pattern"), TestActors.Person);
        Assert.False(withPattern.Succeeded);
        Assert.Contains("pattern", withPattern.Refusal!.Message, StringComparison.Ordinal);

        var withAlert = SubjectQueryCommand.Run(Request(assessmentId, select: "word,alert"), TestActors.Person);
        Assert.False(withAlert.Succeeded);
        Assert.Contains("alert", withAlert.Refusal!.Message, StringComparison.Ordinal);

        var blankId = SubjectQueryCommand.Run(Request("   "), TestActors.Person);
        Assert.False(blankId.Succeeded);
        Assert.Equal(RefusalCodes.QueryStateInvalid, blankId.Refusal!.Code);
        Assert.Equal("in", blankId.Refusal.Facts["flag"]);
    }

    [Fact]
    public void MatchingAtAssessmentState_IsAccepted()
    {
        var assessmentId = RecordAssessment("Coverage", [SignedWord("alpha")]);

        var outcome = SubjectQueryCommand.Run(
            Request(assessmentId, at: "assessment:" + assessmentId),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("assessment:" + assessmentId, outcome.Value!["at"]!.GetValue<string>());
    }

    [Fact]
    public void PartialSignatureReadings_EmitFallbackFieldsAndNoteLimitation()
    {
        var entryId = Id("11111111-1111-1111-1111-111111111111");
        var msa1Id = Id("33333333-3333-3333-3333-333333333333");
        var form1Id = Id("44444444-4444-4444-4444-444444444444");
        var msa2Id = Id("55555555-5555-5555-5555-555555555555");
        var form2Id = Id("66666666-6666-6666-6666-666666666666");
        var inflTypeId = Id("77777777-7777-7777-7777-777777777777");
        var fromCatId = Id("88888888-8888-8888-8888-888888888888");
        var toCatId = Id("99999999-9999-9999-9999-999999999999");
        var candB = Id("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var candA = Id("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var valB = Id("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var valA = Id("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var feat1 = Id("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var feat2 = Id("ffffffff-ffff-ffff-ffff-ffffffffffff");

        var partial = new ReadingSignature([
            new ReadingMorpheme(
                EntryId: entryId,
                SenseId: null,
                SenseCandidates: [candB, candA],
                SenseStatus: ReadingSenseStatus.Ambiguous,
                MsaId: msa1Id,
                AllomorphId: form1Id,
                InflectionTypeId: inflTypeId,
                IsStem: true,
                Derivation: new ReadingDerivation(fromCatId, toCatId),
                FeatureValues: [new ReadingFeatureValue(ReadingFeatureRole.Stem, [feat1, feat2], [valB, valA])]),
            new ReadingMorpheme(
                EntryId: null,
                SenseId: null,
                SenseCandidates: [],
                SenseStatus: ReadingSenseStatus.Unresolved,
                MsaId: msa2Id,
                AllomorphId: form2Id,
                InflectionTypeId: null,
                IsStem: false,
                Derivation: null,
                FeatureValues: []),
        ]);

        var analysis = new ParseAnalysis([
            new ParseMorph("44444444-4444-4444-4444-444444444444", "33333333-3333-3333-3333-333333333333", "77777777-7777-7777-7777-777777777777", null),
            new ParseMorph("66666666-6666-6666-6666-666666666666", "55555555-5555-5555-5555-555555555555", null, "guessed-affix"),
        ])
        {
            Signature = partial,
        };
        var word = new AssessedWord("partial", "analysed", [])
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "partial", 1, false, false, false, [analysis], []),
        };
        var assessmentId = RecordAssessment("Coverage", [word]);

        var outcome = SubjectQueryCommand.Run(
            Request(assessmentId, select: "word,signature,entry,morph"),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains(outcome.Value!["limitations"]!.AsArray(), item =>
            item!.GetValue<string>().Contains("lacked a complete canonical signature", StringComparison.Ordinal));

        var row = outcome.Value["rows"]![0]!.AsObject();
        var sig = row["signature"]!.AsArray();
        Assert.Equal(2, sig.Count);
        var first = sig[0]!.AsObject();
        Assert.Equal(entryId, first["entryId"]!.GetValue<string>());
        Assert.Equal(inflTypeId, first["inflectionTypeId"]!.GetValue<string>());
        Assert.True(first["isStem"]!.GetValue<bool>());
        Assert.Equal([candA, candB], first["senseCandidates"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal($"{valB},{valA}", first["features"]![$"stem:{feat1}/{feat2}"]!.GetValue<string>());
        Assert.Equal(fromCatId, first["derivation"]!["fromCategoryId"]!.GetValue<string>());
        Assert.Equal(toCatId, first["derivation"]!["toCategoryId"]!.GetValue<string>());

        var second = sig[1]!.AsObject();
        Assert.Null(second["entryId"]);
        Assert.Null(second["senseId"]);
        Assert.False(second["isStem"]!.GetValue<bool>());
        Assert.Equal("guessed-affix", second["guessedString"]!.GetValue<string>());

        Assert.Equal([entryId], row["entry"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal([entryId], row["morph"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        var grouped = SubjectQueryCommand.Run(Request(assessmentId, group: "signature"), TestActors.Person);
        Assert.True(grouped.Succeeded, grouped.Refusal?.Message);
        Assert.Equal($"{entryId} + {msa2Id}", grouped.Value!["groups"]![0]!["signature"]!.GetValue<string>());
    }

    [Fact]
    public void RepeatedMorphOccurrences_PopulateRepeatsOnlyWhenShownMorphsAdds()
    {
        var stemEntry = Id("11111111-1111-1111-1111-111111111111");
        var stemSense = Id("22222222-2222-2222-2222-222222222222");
        var stemMsa = Id("33333333-3333-3333-3333-333333333333");
        var stemForm = Id("44444444-4444-4444-4444-444444444444");
        var affixEntry = Id("55555555-5555-5555-5555-555555555555");
        var affixSense = Id("66666666-6666-6666-6666-666666666666");
        var affixMsa = Id("77777777-7777-7777-7777-777777777777");
        var affixForm = Id("88888888-8888-8888-8888-888888888888");
        var extraFormGuid = "99999999-9999-9999-9999-999999999999";
        var extraFormId = Id(extraFormGuid);

        var stemMorph = new ParseMorph("44444444-4444-4444-4444-444444444444", "33333333-3333-3333-3333-333333333333", null, null);
        var affixMorph = new ParseMorph("88888888-8888-8888-8888-888888888888", "77777777-7777-7777-7777-777777777777", null, null);
        var unmappedMorph = new ParseMorph(extraFormGuid, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", null, null);

        var signed = new ReadingSignature([
            new ReadingMorpheme(stemEntry, stemSense, [], ReadingSenseStatus.Resolved, stemMsa, stemForm, null, true, null, []),
            new ReadingMorpheme(affixEntry, affixSense, [], ReadingSenseStatus.Resolved, affixMsa, affixForm, null, false, null, []),
        ]);

        var repeatedAnalysis = new ParseAnalysis([stemMorph, affixMorph])
        {
            Signature = signed,
            Occurrences =
            [
                [stemMorph, affixMorph, affixMorph],
                [stemMorph, affixMorph, unmappedMorph],
                [stemMorph, affixMorph, affixMorph],
            ],
        };
        var plainAnalysis = new ParseAnalysis([stemMorph, affixMorph])
        {
            Signature = signed,
            Occurrences = [[stemMorph, affixMorph]],
        };

        var assessmentId = RecordAssessment("Coverage",
        [
            new AssessedWord("rep", "analysed", [])
            {
                Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "rep", 1, false, false, false, [repeatedAnalysis], []),
            },
            new AssessedWord("plain", "analysed", [])
            {
                Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "plain", 1, false, false, false, [plainAnalysis], []),
            },
        ]);

        var outcome = SubjectQueryCommand.Run(Request(assessmentId, select: "word,repeats"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var rows = outcome.Value!["rows"]!.AsArray().ToDictionary(r => r!["word"]!.GetValue<string>(), r => r!.AsObject());
        var repeats = rows["rep"]["repeats"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(
            [
                $"{stemEntry} + {affixEntry} + {affixEntry}",
                $"{stemEntry} + {affixEntry} + {extraFormId}",
            ],
            repeats);
        Assert.False(rows["plain"].ContainsKey("repeats"));
    }

    [Fact]
    public void SlotAndFormClass_RefuseWhenBaselineProjectCopyCannotBeOpened()
    {
        var assessmentId = RecordAssessment("Coverage", [SignedWord("alpha", SignedReading(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444",
            isStem: false))]);

        var noBaselineSlot = SubjectQueryCommand.Run(Request(assessmentId, group: "slot"), TestActors.Person);
        Assert.False(noBaselineSlot.Succeeded);
        Assert.Contains("current Baseline's project copy", noBaselineSlot.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal("group", noBaselineSlot.Refusal.Facts["argument"]);

        var noBaselineClass = SubjectQueryCommand.Run(Request(assessmentId, select: "word,form-class"), TestActors.Person);
        Assert.False(noBaselineClass.Succeeded);
        Assert.Contains("current Baseline's project copy", noBaselineClass.Refusal!.Message, StringComparison.Ordinal);

        // Also when a Baseline row exists but its project file is gone.
        var missingBaselinePath = Path.Combine(_root, "missing-baseline", "sample.fwdata");
        var recorded = ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, locator) =>
        {
            var summary = new ProjectSummarySnapshot(0, 0, 0, 0, [], []);
            new BaselineRepository(database).Record(
                ProjectWorkspaceKey.Compute(locator),
                new BaselinePublication(Path.GetDirectoryName(missingBaselinePath)!, missingBaselinePath,
                    new BaselineToken("project-1", "sha256:" + new string('a', 64), "1", "2026-09-05T11:02:00Z", "sha256:" + new string('b', 64))),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty, summary);
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);

        var goneBaseline = SubjectQueryCommand.Run(Request(assessmentId, group: "form-class"), TestActors.Person);
        Assert.False(goneBaseline.Succeeded);
        Assert.Contains("current Baseline's project copy", goneBaseline.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CompoundWhereWordFilters_ExtractExpectedSetsAndSkipUnrelatedRows()
    {
        var sig1 = SignedReading(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444");
        var sig2 = SignedReading(
            "55555555-5555-5555-5555-555555555555",
            "66666666-6666-6666-6666-666666666666",
            "77777777-7777-7777-7777-777777777777",
            "88888888-8888-8888-8888-888888888888");
        var assessmentId = RecordAssessment("Coverage",
        [
            SignedWord("alpha", sig1),
            SignedWord("beta", sig2),
            SignedWord("gamma", sig1),
            SignedWord("other", sig1),
        ]);

        using (var connection = new SqliteConnection($"Data Source={StorePath()};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE WordResults SET ExtraJson = '{bad' WHERE Word = 'other';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var inList = SubjectQueryCommand.Run(Request(assessmentId, where: "word in alpha,beta"), TestActors.Person);
        Assert.True(inList.Succeeded, inList.Refusal?.Message);
        Assert.Equal(4, inList.Value!["counts"]!["words"]!.GetValue<long>());
        Assert.Equal(2, inList.Value["counts"]!["scannedWords"]!.GetValue<long>());
        Assert.Equal(["alpha", "beta"], inList.Value["rows"]!.AsArray().Select(r => r!["word"]!.GetValue<string>()).ToArray());

        var orWords = SubjectQueryCommand.Run(Request(assessmentId, where: "word is alpha or word is beta"), TestActors.Person);
        Assert.True(orWords.Succeeded, orWords.Refusal?.Message);
        Assert.Equal(2, orWords.Value!["counts"]!["scannedWords"]!.GetValue<long>());
        Assert.Equal(["alpha", "beta"], orWords.Value["rows"]!.AsArray().Select(r => r!["word"]!.GetValue<string>()).ToArray());

        var disjoint = SubjectQueryCommand.Run(Request(assessmentId, where: "word is alpha and word is beta"), TestActors.Person);
        Assert.True(disjoint.Succeeded, disjoint.Refusal?.Message);
        Assert.Equal(4, disjoint.Value!["counts"]!["words"]!.GetValue<long>());
        Assert.Equal(0, disjoint.Value["counts"]!["scannedWords"]!.GetValue<long>());
        Assert.Equal(0, disjoint.Value["total"]!.GetValue<int>());

        var wordAndEntryHit = SubjectQueryCommand.Run(Request(assessmentId, where: $"word is alpha and entry is {sig1.EntryId}"), TestActors.Person);
        Assert.True(wordAndEntryHit.Succeeded, wordAndEntryHit.Refusal?.Message);
        Assert.Equal(1, wordAndEntryHit.Value!["counts"]!["scannedWords"]!.GetValue<long>());
        Assert.Equal(1, wordAndEntryHit.Value["total"]!.GetValue<int>());

        var wordAndEntryMiss = SubjectQueryCommand.Run(Request(assessmentId, where: $"word is alpha and entry is {sig2.EntryId}"), TestActors.Person);
        Assert.True(wordAndEntryMiss.Succeeded, wordAndEntryMiss.Refusal?.Message);
        Assert.Equal(1, wordAndEntryMiss.Value!["counts"]!["scannedWords"]!.GetValue<long>());
        Assert.Equal(0, wordAndEntryMiss.Value["total"]!.GetValue<int>());

        // A union containing a non-word branch cannot narrow the decode set and hits the corrupted row.
        var nonNarrowableOr = SubjectQueryCommand.Run(Request(assessmentId, where: $"word is alpha or entry is {sig1.EntryId}"), TestActors.Person);
        Assert.False(nonNarrowableOr.Succeeded);
        Assert.Equal(RefusalCodes.AssessmentInvalidEvidence, nonNarrowableOr.Refusal!.Code);
    }

    [Fact]
    public void MultiLayerAssessments_ReadLayeredWordsThroughGetMatchingWordsAndReadWordBatches()
    {
        var sigBase = SignedReading(
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444");
        var sigDelta1 = SignedReading(
            "55555555-5555-5555-5555-555555555555",
            "66666666-6666-6666-6666-666666666666",
            "77777777-7777-7777-7777-777777777777",
            "88888888-8888-8888-8888-888888888888");
        var sigDelta2 = SignedReading(
            "99999999-9999-9999-9999-999999999999",
            "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
            "cccccccc-cccc-cccc-cccc-cccccccccccc");

        var baseId = RecordAssessment("Coverage",
        [
            SignedWord("alpha", sigBase),
            SignedWord("beta", sigBase),
            SignedWord("gamma", sigBase),
        ]);
        var delta1Id = RecordAssessment("Coverage",
        [
            SignedWord("alpha", sigBase),
            SignedWord("beta", sigDelta1),
            SignedWord("gamma", sigBase),
            SignedWord("delta", sigDelta1),
        ], selected: ["alpha", "beta", "gamma", "delta"], baseAssessmentId: baseId);
        var delta2Id = RecordAssessment("Coverage",
        [
            SignedWord("alpha", sigDelta2),
            SignedWord("beta", sigDelta1),
            SignedWord("gamma", sigBase),
            SignedWord("delta", sigDelta1),
            SignedWord("epsilon", sigDelta2),
        ], selected: ["alpha", "beta", "gamma", "delta", "epsilon"], baseAssessmentId: delta1Id);

        using (var connection = new SqliteConnection($"Data Source={StorePath()};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT a.AssessmentId, rl.BaseLayerId
                FROM Assessments a
                JOIN ResultLayers rl ON rl.LayerId = a.LayerId
                WHERE a.AssessmentId IN ($d1, $d2);
                """;
            cmd.Parameters.AddWithValue("$d1", delta1Id);
            cmd.Parameters.AddWithValue("$d2", delta2Id);
            var bases = new Dictionary<string, bool>(StringComparer.Ordinal);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) bases[reader.GetString(0)] = !reader.IsDBNull(1);
            Assert.True(bases[delta1Id]);
            Assert.True(bases[delta2Id]);
        }

        var check = ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, _) =>
        {
            var repo = new AssessmentRepository(database);
            var matched = repo.GetMatchingWords(delta2Id, w => w is "alpha" or "beta" or "gamma" or "epsilon");
            var byWord = Assert.IsType<AssessmentRecordDetails.Words>(matched.Details).Rows
                .ToDictionary(w => w.Word, w => w.Morphology!.Analyses[0].Signature!.EntryId, StringComparer.Ordinal);
            Assert.Equal(4, byWord.Count);
            Assert.Equal(sigDelta2.EntryId, byWord["alpha"]);
            Assert.Equal(sigDelta1.EntryId, byWord["beta"]);
            Assert.Equal(sigBase.EntryId, byWord["gamma"]);
            Assert.Equal(sigDelta2.EntryId, byWord["epsilon"]);

            var allBatched = repo.ReadWordBatches(delta2Id).SelectMany(b => b)
                .ToDictionary(w => w.Word, w => w.Morphology!.Analyses[0].Signature!.EntryId, StringComparer.Ordinal);
            Assert.Equal(5, allBatched.Count);
            Assert.Equal(sigDelta1.EntryId, allBatched["delta"]);

            var filteredBatched = repo.ReadWordBatches(delta2Id, ["beta", "gamma"]).SelectMany(b => b)
                .ToDictionary(w => w.Word, w => w.Morphology!.Analyses[0].Signature!.EntryId, StringComparer.Ordinal);
            Assert.Equal(2, filteredBatched.Count);
            Assert.Equal(sigDelta1.EntryId, filteredBatched["beta"]);
            Assert.Equal(sigBase.EntryId, filteredBatched["gamma"]);
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(check.Succeeded, check.Refusal?.Message);

        var query = SubjectQueryCommand.Run(Request(delta2Id, where: "word in alpha,gamma", select: "word,entry"), TestActors.Person);
        Assert.True(query.Succeeded, query.Refusal?.Message);
        Assert.Equal(5, query.Value!["counts"]!["words"]!.GetValue<long>());
        Assert.Equal(2, query.Value["counts"]!["scannedWords"]!.GetValue<long>());
        var entriesByWord = query.Value["rows"]!.AsArray()
            .ToDictionary(r => r!["word"]!.GetValue<string>(), r => r!["entry"]![0]!.GetValue<string>(), StringComparer.Ordinal);
        Assert.Equal(sigDelta2.EntryId, entriesByWord["alpha"]);
        Assert.Equal(sigBase.EntryId, entriesByWord["gamma"]);
    }

    [Collection(LcmCacheParallelCollections.Group3)]
    public sealed class BaselineCauseTests(PristineProjectFixture pristine)
    {
        [Fact]
        public void SlotAndFormClass_GroupFromCurrentBaselineProjectCopy()
        {
            var projectPath = pristine.CopyProjectFile();
            string slotId;
            string classId;
            string affixEntryId;
            string affixSenseId;
            string affixMsaId;
            string affixFormId;
            string stemEntryId = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
            string stemSenseId = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
            string stemMsaId;
            string stemFormId = CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId).Value;

            using (var cache = new FwDataProjectLoader().LoadPrivateCache(projectPath))
            {
                var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
                var stemEntry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
                stemMsaId = CanonicalId.FromGuid(stemEntry.MorphoSyntaxAnalysesOC.First().Guid).Value;

                IMoInflClass inflClass = null!;
                IMoInflAffixSlot slot = null!;
                ILexEntry affixEntry = null!;
                ILexSense affixSense = null!;
                IMoInflAffMsa affixMsa = null!;
                IMoAffixAllomorph affixForm = null!;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    inflClass = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
                    pos.InflectionClassesOC.Add(inflClass);
                    inflClass.Name.SetAnalysisDefaultWritingSystem("ClassA");

                    slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
                    pos.AffixSlotsOC.Add(slot);
                    slot.Name.SetAnalysisDefaultWritingSystem("SuffixSlot");

                    affixEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                    affixForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                    affixEntry.LexemeFormOA = affixForm;
                    affixForm.Form.SetVernacularDefaultWritingSystem("ka");
                    affixForm.InflectionClassesRC.Add(inflClass);

                    affixMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                    affixEntry.MorphoSyntaxAnalysesOC.Add(affixMsa);
                    affixMsa.PartOfSpeechRA = pos;
                    affixMsa.SlotsRC.Add(slot);

                    affixSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                    affixEntry.SensesOS.Add(affixSense);
                    affixSense.Gloss.SetAnalysisDefaultWritingSystem("PL");
                    affixSense.MorphoSyntaxAnalysisRA = affixMsa;
                });
                new FwDataProjectLoader().SavePrivate(cache);

                slotId = CanonicalId.FromGuid(slot.Guid).Value;
                classId = CanonicalId.FromGuid(inflClass.Guid).Value;
                affixEntryId = CanonicalId.FromGuid(affixEntry.Guid).Value;
                affixSenseId = CanonicalId.FromGuid(affixSense.Guid).Value;
                affixMsaId = CanonicalId.FromGuid(affixMsa.Guid).Value;
                affixFormId = CanonicalId.FromGuid(affixForm.Guid).Value;
            }

            var sig = new ReadingSignature([
                new ReadingMorpheme(stemEntryId, stemSenseId, [], ReadingSenseStatus.Resolved, stemMsaId, stemFormId, null, true, null, []),
                new ReadingMorpheme(affixEntryId, affixSenseId, [], ReadingSenseStatus.Resolved, affixMsaId, affixFormId, null, false, null, []),
            ]);
            var assessmentId = CanonicalId.Mint("assessment/").Value;
            var setup = ProjectStoreCommand.Run<string>(projectPath, ProductVersion, (database, locator) =>
            {
                var summary = new ProjectSummarySnapshot(1, 1, 1, 1, ["word"], []);
                new BaselineRepository(database).Record(
                    ProjectWorkspaceKey.Compute(locator),
                    new BaselinePublication(Path.GetDirectoryName(projectPath)!, projectPath,
                        new BaselineToken("project-1", "sha256:" + new string('a', 64), "1", "2026-09-05T11:02:00Z", "sha256:" + new string('b', 64))),
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty, summary);

                new AssessmentRepository(database).Record(new NewAssessmentRecord(
                    AssessmentId: assessmentId,
                    ProposalId: null,
                    ProposalIntentDigest: null,
                    Assessor: "pangloss",
                    Kind: "Coverage",
                    ScopeJson: """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                    ScopeDigest: "sha256:" + new string('a', 64),
                    Subject: new AssessmentSubject.Words(Selection.Create("test", ["word"]), "none", "1"),
                    BaselineToken: JsonSerializer.Serialize(
                        new BaselineToken("project-1", "sha256:" + new string('a', 64), "1", "2026-09-05T11:02:00Z", "sha256:" + new string('b', 64)),
                        SIL.Motif.Contract.MotifJson.CreateOptions()),
                    OutcomeDigest: "sha256:" + new string('b', 64),
                    SemanticDigest: "sha256:" + new string('c', 64),
                    GrammarSourceSha256: GrammarSha,
                    ModelFingerprint: "model",
                    Pipeline: "pipeline",
                    DiagnosticCount: 0,
                    Material: new AssessmentRecordMaterial.Words([SignedWord("word", sig)])));
                return CommandOutcome<string>.Success(string.Empty);
            });
            Assert.True(setup.Succeeded, setup.Refusal?.Message);

            var bySlot = SubjectQueryCommand.Run(
                new SubjectQueryRequest(projectPath, "readings", Group: "slot", In: "assessment:" + assessmentId),
                TestActors.Person);
            Assert.True(bySlot.Succeeded, bySlot.Refusal?.Message);
            var slotGroups = bySlot.Value!["groups"]!.AsArray()
                .ToDictionary(g => g!["slot"]!.GetValue<string>(), g => g!["count"]!.GetValue<int>());
            Assert.Equal(1, slotGroups[slotId]);

            var byClass = SubjectQueryCommand.Run(
                new SubjectQueryRequest(projectPath, "readings", Group: "form-class", In: "assessment:" + assessmentId),
                TestActors.Person);
            Assert.True(byClass.Succeeded, byClass.Refusal?.Message);
            var classGroups = byClass.Value!["groups"]!.AsArray()
                .ToDictionary(g => g!["formClass"]!.GetValue<string>(), g => g!["count"]!.GetValue<int>());
            Assert.Equal(1, classGroups[classId]);
        }
    }
}
