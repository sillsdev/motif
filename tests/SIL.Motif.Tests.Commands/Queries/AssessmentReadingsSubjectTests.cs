using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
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
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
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

    private string RecordAssessment(string kind, AssessedWord[] assessedWords, string[]? selected = null, string? scopeJson = null)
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
                Material: new AssessmentRecordMaterial.Words(assessedWords)));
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

        // Querying all words hits the corrupted row and refuses cleanly.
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
}
