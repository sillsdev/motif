using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Responses;
using System.Linq;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Store;

/// <summary>Pins that a large Assessment reads back with its words and analyses in the order they were recorded.</summary>
public sealed class AssessmentRecordOrderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-record-order-" + Guid.NewGuid().ToString("N"));

    public AssessmentRecordOrderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void AThousandWordsAndTheirAnalysesComeBackInRecordedOrder()
    {
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        using var database = MotifDatabase.OpenOwned(
            Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var words = Enumerable.Range(0, 1500).Select(index => new AssessedWord(
            "w" + index, index % 2 == 0 ? "analysed" : "no-analysis",
            Enumerable.Range(0, index % 4).Select(analysis =>
                new ParsedAnalysis("cat", ["m" + index, "a" + analysis], analysis, $"digest:{index}:{analysis}")).ToArray())).ToArray();
        var repository = new AssessmentRepository(database);

        repository.Record(new NewAssessmentRecord(
            "a1", null, null, "pangloss", "ParseTime", "{\"words\":\"all\"}", "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("s", words.Select(word => word.Word).ToArray()), "whitespace", "1"),
            "{}", "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(words, null, null, [])));

        var read = repository.Get("a1").Words!;
        Assert.Equal(words.Select(word => word.Word), read.Select(word => word.Word));
        Assert.Equal(words.Select(word => word.Analyses.Select(a => a.IdentityDigest).ToArray()),
            read.Select(word => word.Analyses.Select(a => a.IdentityDigest).ToArray()));
    }

    [Fact]
    public void StoredEvidenceBlobsAreByteIdenticalToASerialBrotliOfTheSameJson()
    {
        var project = new ProjectLocator(Path.Combine(_root, "blob.fwdata"), "project");
        using var database = MotifDatabase.OpenOwned(
            Path.Combine(_root, "blob.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var words = Enumerable.Range(0, 300).Select(index => new AssessedWord("w" + index, "analysed", [])
        {
            Morphology = new ParseWordEvidence("s", index, "w" + index, index, false, false, false,
                [new ParseAnalysis([new ParseMorph("form" + index, null, null, null)])], []),
            Correctness = new WordCorrectness(index, index / 2, "status" + index, [], [index]),
            ReadingGrades = ["g" + index, "h"],
        }).ToArray();
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            "a1", null, null, "pangloss", "ParseTime", "{\"words\":\"all\"}", "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("s", words.Select(word => word.Word).ToArray()), "whitespace", "1"),
            "{}", "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(words, null, null, [])));

        static byte[] Serial(string json)
        {
            using var output = new MemoryStream();
            using (var brotli = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true))
                brotli.Write(Encoding.UTF8.GetBytes(json));
            return output.ToArray();
        }
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.Word, w.MorphologyJson, m.Payload, w.CorrectnessJson, c.Payload, w.ReadingGradesJson, g.Payload
            FROM AssessedWords w
            JOIN AssessmentWordPayloads m ON m.Hash = w.MorphologyJson
            JOIN AssessmentWordPayloads c ON c.Hash = w.CorrectnessJson
            JOIN AssessmentWordPayloads g ON g.Hash = w.ReadingGradesJson
            ORDER BY w.OrdinalIndex;
            """;
        using var reader = command.ExecuteReader();
        var seen = 0;
        foreach (var word in words)
        {
            Assert.True(reader.Read());
            Assert.Equal(word.Word, reader.GetString(0));
            var expected = new[]
            {
                Serial(JsonSerializer.Serialize(word.Morphology, ParseMorphEvidence.StoredJsonOptions)),
                Serial(JsonSerializer.Serialize(word.Correctness, ParseMorphEvidence.JsonOptions)),
                Serial(JsonSerializer.Serialize(word.ReadingGrades)),
            };
            for (var kind = 0; kind < 3; kind++)
            {
                Assert.Equal(expected[kind], (byte[])reader.GetValue(2 + kind * 2));
                Assert.Equal(SHA256.HashData(expected[kind]), (byte[])reader.GetValue(1 + kind * 2));
            }
            seen++;
        }
        Assert.Equal(300, seen);
    }
}
