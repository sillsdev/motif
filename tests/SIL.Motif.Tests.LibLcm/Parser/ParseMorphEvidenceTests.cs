using System.Text.Json;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using Xunit;

namespace SIL.Motif.Tests.Parser;

public sealed class ParseMorphEvidenceTests
{
    private const string Form = "11111111-1111-1111-1111-111111111111";
    private const string Msa = "22222222-2222-2222-2222-222222222222";
    private const string Other = "33333333-3333-3333-3333-333333333333";

    [Fact]
    public void EveryApprovedReadingMustMatchEvenWhenExtraReadingsExist()
    {
        var first = Analysis(Form, Msa);
        var second = Analysis(Other, Msa);
        var result = MorphologyCorrectness.Compare(Row(first, Analysis(Form, Other)),
            [Expected(first), Expected(second)]);
        Assert.Equal(2, result.Expected);
        Assert.Equal(1, result.Matched);
        Assert.Equal("unmatched", result.Status);
        Assert.Equal("covered", MorphologyCorrectness.Compare(Row(first, second, Analysis(Form, Other)),
            [Expected(first), Expected(second)]).Status);
    }

    [Fact]
    public void IncompleteCasesCannotProveApprovedPreservation()
    {
        var analysis = Analysis(Form, Msa);
        var first = Row(analysis) with { Capped = true, TimedOut = true };
        var result = MorphologyCorrectness.Compare(first, [Expected(analysis)]);
        Assert.Equal(1, result.Matched);
        Assert.Equal("incomplete", result.Status);
        var later = Row(analysis) with { Index = 1 };
        Assert.Equal("covered", MorphologyCorrectness.Compare(later, [Expected(analysis)]).Status);
    }

    [Fact]
    public void MorphOrderInflectionAndGuessedTextAreConstitutive()
    {
        var first = new ParseMorph(Form, Msa, Other, null);
        var second = new ParseMorph(Other, Msa, null, null);
        var expected = Expected(new ParseAnalysis([first, second]));
        Assert.Equal("unmatched", MorphologyCorrectness.Compare(Row(new ParseAnalysis([second, first])), [expected]).Status);
        Assert.Equal("unmatched", MorphologyCorrectness.Compare(Row(new ParseAnalysis([first with { InflType = null }, second])), [expected]).Status);
        var guessed = new ParseAnalysis([first with { GuessedString = "guessed" }]);
        var approved = new ApprovedMorphology([new ApprovedMorph(first.Form, first.Msa, first.InflType, ["different", "guessed"])]);
        Assert.Equal("covered", MorphologyCorrectness.Compare(Row(guessed), [approved]).Status);
        Assert.Equal("unmatched", MorphologyCorrectness.Compare(Row(guessed),
            [approved with { Morphs = [approved.Morphs[0] with { Forms = ["different"] }] }]).Status);
    }

    [Fact]
    public void UnknownProjectionAndAbsentExpectationsAreExplicit()
    {
        var analysis = Analysis(Form, Msa);
        Assert.Equal("unavailable", MorphologyCorrectness.Compare(Row() with { Unavailable = ["source IDs missing"] }, [Expected(analysis)]).Status);
        Assert.Equal("no-expectations", MorphologyCorrectness.Compare(Row(analysis), []).Status);
        var interrupted = MorphologyCorrectness.Compare(Row(analysis) with
            { Capped = true, Unavailable = ["missing source identity"] }, [Expected(analysis)]);
        Assert.Equal("incomplete", interrupted.Status);
        Assert.Single(interrupted.Unavailable);
        var missingApproved = new ApprovedMorphology([new(null, Msa, null, ["text"])]);
        Assert.Equal("unavailable", MorphologyCorrectness.Compare(Row(analysis), [missingApproved]).Status);
    }

    [Fact]
    public void WirePreservesDuplicateSurfacesByCaseAndRejectsCorruption()
    {
        var row = Row(Analysis(Form, Msa));
        var wire = JsonSerializer.Serialize(row, ParseMorphEvidence.JsonOptions);
        var next = JsonSerializer.Serialize(row with { Index = 1 }, ParseMorphEvidence.JsonOptions);
        Assert.Equal(2, ParseMorphEvidence.Read(wire + "\n" + next, ["word", "word"]).Count);
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(wire + "\n" + wire, ["word", "word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(wire.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(wire.Replace("\"index\":0", "\"index\":0,\"index\":1"), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(wire.Replace(Form, "42"), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(
            wire.Replace("\"" + Form + "\"", "null").Replace("\"guessedString\":null", "\"guessedString\":\"word\""), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(wire.Replace("\"capped\":false,", ""), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(wire.Replace("\"capped\":false", "\"capped\":false,\"invented\":true"), ["word"]));
    }

    [Fact]
    public void TrialReadingFactsStayOutsideTheParserWireContract()
    {
        var analysis = Analysis(Form, Msa);
        var captured = analysis with { Signature = new([]), MorphemeAcceptance = [ReadingAcceptance.Unresolved] };
        var wire = JsonSerializer.Serialize(Row(analysis), ParseMorphEvidence.JsonOptions);
        Assert.Equal(wire, JsonSerializer.Serialize(Row(captured), ParseMorphEvidence.JsonOptions));
        foreach (var property in new[] { "signature", "morphemeAcceptance" })
        {
            var extra = wire.Replace("\"morphs\":[", "\"" + property + "\":null,\"morphs\":[");
            Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(extra, ["word"]));
        }
    }

    [Fact]
    public void WireAcceptsUnsegmentableAtOnlyOnInvalidShapeWithoutEmittingIt()
    {
        var invalidRow = Row() with { InvalidShape = true };
        var wire = JsonSerializer.Serialize(invalidRow, ParseMorphEvidence.JsonOptions);
        var withPos = wire.Replace("\"invalidShape\":true", "\"invalidShape\":true,\"unsegmentableAt\":{\"charIndex\":0,\"offset\":0}");
        var parsed = Assert.Single(ParseMorphEvidence.Read(withPos, ["word"]));
        Assert.True(parsed.InvalidShape);
        Assert.Equal(new UnsegmentablePosition(0, 0), parsed.UnsegmentableAt);
        Assert.DoesNotContain("unsegmentableAt", JsonSerializer.Serialize(parsed, ParseMorphEvidence.JsonOptions));
        Assert.Contains("unsegmentableAt", JsonSerializer.Serialize(parsed, ParseMorphEvidence.StoredJsonOptions));

        // Property order: unsegmentableAt appearing before invalidShape is still accepted.
        var reordered = wire.Replace("\"invalidShape\":true", "\"unsegmentableAt\":{\"charIndex\":2,\"offset\":2},\"invalidShape\":true");
        var parsedReordered = Assert.Single(ParseMorphEvidence.Read(reordered, ["word"]));
        Assert.Equal(new UnsegmentablePosition(2, 2), parsedReordered.UnsegmentableAt);

        var validWire = JsonSerializer.Serialize(Row(Analysis(Form, Msa)), ParseMorphEvidence.JsonOptions);
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(
            validWire.Replace("\"invalidShape\":false", "\"invalidShape\":false,\"unsegmentableAt\":{\"charIndex\":0,\"offset\":0}"), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(
            wire.Replace("\"invalidShape\":true", "\"invalidShape\":true,\"unsegmentableAt\":{\"charIndex\":-1,\"offset\":0}"), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(
            wire.Replace("\"invalidShape\":true", "\"invalidShape\":true,\"unsegmentableAt\":{\"charIndex\":0,\"offset\":-1}"), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(
            wire.Replace("\"invalidShape\":true", "\"invalidShape\":true,\"unsegmentableAt\":{\"charIndex\":0}"), ["word"]));
        Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(
            wire.Replace("\"invalidShape\":true", "\"invalidShape\":true,\"unsegmentableAt\":{\"charIndex\":0,\"offset\":0,\"extra\":1}"), ["word"]));
    }

    [Fact]
    public void AWordPastTheWordLimitIsRefusedByParseMorphEvidence()
    {
        const string wire = """{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":0,"word":"word","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[],"unavailable":[],"notParsed":true}""";

        var exception = Assert.Throws<InvalidDataException>(() => ParseMorphEvidence.Read(wire, ["word"]));

        Assert.Contains("--max-words all", exception.Message);
        Assert.Contains("1 word", exception.Message);
    }

    [Fact]
    public void AWireRowsOccurrencesAreKeptWithoutChangingWhatIsCounted()
    {
        var morph = $$"""{"form":"{{Form}}","msa":"{{Msa}}","inflType":null,"guessedString":null}""";
        var occurrence = $$"""{"form":"{{Form}}","msa":"{{Msa}}","inflType":null,"guessedString":null,"entry":"{{Other}}","application":0}""";
        string Reading(int times) =>
            $$"""{"morphs":[{{morph}}],"morphOccurrences":[{{string.Join(",", Enumerable.Repeat(occurrence, times))}}]}""";
        var wire = $$"""{"schema":"{{ParseMorphEvidence.Schema}}","schemaVersion":1,"index":0,"word":"word","elapsedMs":1,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[{{Reading(2)}},{{Reading(3)}}],"unavailable":[]}""";

        var row = Assert.Single(ParseMorphEvidence.Read(wire, ["word"]));

        var analysis = Assert.Single(row.Analyses);
        Assert.Single(analysis.Morphs);
        Assert.Equal("covered", MorphologyCorrectness.Compare(row, [Expected(Analysis(Form, Msa))]).Status);
        var stored = JsonSerializer.Serialize(analysis, ParseMorphEvidence.StoredJsonOptions);
        using var kept = JsonDocument.Parse(stored);
        Assert.Equal(2, kept.RootElement.GetProperty("occurrences").GetArrayLength());
        using var compared = JsonDocument.Parse(JsonSerializer.Serialize(analysis, ParseMorphEvidence.JsonOptions));
        Assert.Equal(["morphs"], compared.RootElement.EnumerateObject().Select(member => member.Name));
    }

    private static ParseAnalysis Analysis(string form, string msa) => new([new(form, msa, null, null)]);
    private static ApprovedMorphology Expected(ParseAnalysis analysis) => new(analysis.Morphs
        .Select(morph => new ApprovedMorph(morph.Form, morph.Msa, morph.InflType, [])).ToArray());
    private static ParseWordEvidence Row(params ParseAnalysis[] analyses) =>
        new(ParseMorphEvidence.Schema, 0, "word", 12, false, false, false, analyses, []);
}
