using System.Text.Json;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

/// <summary>Regression tests for #2737: <c>motif assess --json</c> preserves repeated morphemes in order.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class RepeatedMorphAssessTests
{
    private static readonly string Form1 = "a413436c-d18e-8a6a-a32a-e8b904419f81";
    private static readonly string Msa1 = "56a3447c-28ac-8a04-a939-e65382ee3898";
    private static readonly string Form9 = "525a1ac1-ddf7-8bf5-9a2d-da323512f317";
    private static readonly string Msa9 = "837f57da-535f-8b54-8715-7a730c19eca6";
    private static readonly string Form3 = "ea8771ac-6b8b-80f4-b7e6-b3c9efd1e948";
    private static readonly string Msa3 = "e66db04c-552b-8cb4-8456-55fe88cb4e05";
    private static readonly string Entry1 = "11111111-1111-1111-1111-111111111111";
    private static readonly string Sense1 = "11111111-1111-1111-1111-222222222222";
    private static readonly string Entry9 = "99999999-9999-9999-9999-111111111111";
    private static readonly string Sense9 = "99999999-9999-9999-9999-222222222222";
    private static readonly string Entry3 = "33333333-3333-3333-3333-111111111111";
    private static readonly string Sense3 = "33333333-3333-3333-3333-222222222222";

    private static string Id(string guid) => CanonicalId.FromGuid(Guid.Parse(guid)).Value;

    private static ReadingMorpheme Morpheme(string entry, string sense, string msa, string form, bool isStem) =>
        new(Id(entry), Id(sense), [], ReadingSenseStatus.Resolved, Id(msa), Id(form), null, isStem, null, []);

    private static ParseWordEvidence Evidence(string word, ParseMorph[] morphs, ParseMorph[] occurrences,
        ReadingMorpheme[] sigMorphemes, ReadingAcceptance[] acceptance)
    {
        var analysis = new ParseAnalysis(morphs)
        {
            Occurrences = [occurrences],
            Signature = new ReadingSignature([.. sigMorphemes]),
            MorphemeAcceptance = acceptance,
        };
        return new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 5, false, false, false, [analysis], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };
    }

    [Fact]
    public void AssessRowPreservesRepeatedMorphemesAndDoesNotCollideWithShorterWord()
    {
        var d1 = new ParseMorph(Form1, Msa1, null, null);
        var d9 = new ParseMorph(Form9, Msa9, null, null);
        var d3 = new ParseMorph(Form3, Msa3, null, null);
        var m1 = Morpheme(Entry1, Sense1, Msa1, Form1, isStem: false);
        var m9 = Morpheme(Entry9, Sense9, Msa9, Form9, isStem: false);
        var m3 = Morpheme(Entry3, Sense3, Msa3, Form3, isStem: true);

        var row1913 = AssessmentWordRows.FromRecorded(new AssessedWord("1913", "analysed", [], 5)
        {
            Morphology = Evidence("1913",
                morphs: [d1, d9, d3],
                occurrences: [d1, d9, d1, d3],
                sigMorphemes: [m1, m9, m3],
                acceptance: [ReadingAcceptance.LexiconBacked, ReadingAcceptance.Unresolved, ReadingAcceptance.LexiconBacked]),
        });
        var row193 = AssessmentWordRows.FromRecorded(new AssessedWord("193", "analysed", [], 5)
        {
            Morphology = Evidence("193",
                morphs: [d1, d9, d3],
                occurrences: [d1, d9, d3],
                sigMorphemes: [m1, m9, m3],
                acceptance: [ReadingAcceptance.LexiconBacked, ReadingAcceptance.Unresolved, ReadingAcceptance.LexiconBacked]),
        });

        var a1913 = Assert.Single(row1913.Morphology!.Analyses);
        var a193 = Assert.Single(row193.Morphology!.Analyses);

        Assert.Equal([d1, d9, d1, d3], a1913.Morphs);
        Assert.Equal(new ReadingSignature([m1, m9, m1, m3]), a1913.Signature);
        Assert.Equal(4, a1913.Signature!.Morphemes.Length);
        Assert.Equal(
            [ReadingAcceptance.LexiconBacked, ReadingAcceptance.Unresolved, ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked],
            a1913.MorphemeAcceptance);
        Assert.NotEqual(a193.Signature!.Id, a1913.Signature!.Id);

        var sha = "sha256:" + new string('0', 64);
        var json = AssessSummary.Full(new AssessCommandResponse(
            new BaselineCaptureResponse(new BaselineToken(sha, sha, "1", "2026-01-01T00:00:00Z", sha, null, null), "/tmp/project.fwdata", DateTimeOffset.Parse("2026-01-01T00:00:00Z"), false, false),
            new SelectionProjection(["1913", "193"], []),
            ["assess-1"], "summary")
        {
            Words = [row1913, row193],
        });
        var word1913 = json["words"]![0]!["morphology"]!["analyses"]![0]!;
        Assert.Equal(4, word1913["morphs"]!.AsArray().Count);
        Assert.Equal(4, word1913["signature"]!["morphemes"]!.AsArray().Count);
        Assert.Equal(4, word1913["morphemeAcceptance"]!.AsArray().Count);
    }

    [Fact]
    public void ParserReadingReaderReceivesExpandedMorphsAndDistinctSignature()
    {
        using var fixture = new PristineProjectFixture();
        using var cache = fixture.NewScratch();
        var d1 = new ParseMorph(Form1, Msa1, null, null);
        var d9 = new ParseMorph(Form9, Msa9, null, null);
        var d3 = new ParseMorph(Form3, Msa3, null, null);
        var m1 = Morpheme(Entry1, Sense1, Msa1, Form1, isStem: false);
        var m9 = Morpheme(Entry9, Sense9, Msa9, Form9, isStem: false);
        var m3 = Morpheme(Entry3, Sense3, Msa3, Form3, isStem: true);

        var row1913 = AssessmentWordRows.FromRecorded(new AssessedWord("1913", "analysed", [], 5)
        {
            Morphology = Evidence("1913", [d1, d9, d3], [d1, d9, d1, d3], [m1, m9, m3],
                [ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked]),
        });
        var row193 = AssessmentWordRows.FromRecorded(new AssessedWord("193", "analysed", [], 5)
        {
            Morphology = Evidence("193", [d1, d9, d3], [d1, d9, d3], [m1, m9, m3],
                [ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked]),
        });

        var reading1913 = Assert.Single(ParserReadingReader.Read(cache, "test", row1913.Morphology!));
        var reading193 = Assert.Single(ParserReadingReader.Read(cache, "test", row193.Morphology!));
        Assert.Equal(4, reading1913.Morphs.Count);
        Assert.Equal(4, reading1913.Signature!.Morphemes.Length);
        Assert.Equal(3, reading193.Morphs.Count);
        Assert.NotEqual(reading193.Signature!.Id, reading1913.Signature!.Id);
    }
}
