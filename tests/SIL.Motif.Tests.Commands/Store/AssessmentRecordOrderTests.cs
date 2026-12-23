using System;
using System.IO;
using SIL.Motif.Contract.Responses;
using System.Linq;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Store;

/// <summary>Pins that a large Assessment reads back with its words and readings in the order they were recorded.</summary>
public sealed class AssessmentRecordOrderTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-record-order-");

    public AssessmentRecordOrderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void AThousandWordsAndTheirReadingsComeBackInRecordedOrder()
    {
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        using var database = MotifDatabase.OpenOwned(
            Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var words = Enumerable.Range(0, 1500).Select(index => new AssessedWord(
            "w" + index, index % 2 == 0 ? "analysed" : "no-analysis", [])
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "w" + index, 0, false, false, false,
                [.. Enumerable.Range(0, index % 4).Select(analysis =>
                    new ParseAnalysis([new ParseMorph("m" + index, "a" + analysis, null, null)]))], []),
        }).ToArray();
        var repository = new AssessmentRepository(database);

        repository.Record(new NewAssessmentRecord(
            "a1", null, null, "pangloss", "Coverage", "{\"words\":\"all\"}", "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("s", words.Select(word => word.Word).ToArray()), "whitespace", "1"),
            "{}", "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(words)));

        var read = repository.Get("a1").Words!;
        Assert.Equal(words.Select(word => word.Word), read.Select(word => word.Word));
        static string[] Readings(AssessedWord word) =>
            [.. word.Morphology!.Analyses.Select(reading => reading.Morphs[0].Form + " " + reading.Morphs[0].Msa)];
        Assert.Equal(words.Select(Readings), read.Select(Readings));
    }
}
