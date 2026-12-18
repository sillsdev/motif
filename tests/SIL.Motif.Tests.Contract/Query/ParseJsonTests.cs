using System.Text;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>The one JSON shape of a reading, from made-up readings.</summary>
public sealed class ParseJsonTests
{
    private static readonly string[] English = ["en"];

    private static ReadingMorph Morph(string form, string text, MorphPlace place, MorphLexicon? lexicon = null, string? listed = null) =>
        new(form, "m-" + form, text, place, Lexicon: lexicon, ListedForm: listed);

    private static MorphPlace At(params (int Start, int End)[] spans) => new MorphPlace.Placed([.. spans.Select(span => new MorphSpan(span.Start, span.End))]);

    private static MorphLexicon Found(params LexiconSense[] senses) => new(true, "e", "head", MorphKinds.Stem, "stem", "N", Senses: senses);

    private static System.Text.Json.Nodes.JsonObject Json(RowParse parse, string[]? ws = null) => ParseJson.Of(parse, ws ?? English);

    private static System.Text.Json.Nodes.JsonObject Morphs(WordReading reading, int at) => Json(new RowParse("parsed", "abc", [reading]))["readings"]!.AsArray()[0]!["morphs"]!.AsArray()[at]!.AsObject();

    [Fact]
    public void AZeroMorphAndADeletedOneHaveNoSpansAndTheListedFormTellsThemApart()
    {
        var reading = new WordReading([Morph("zero", "", At(), Found(), listed: null), Morph("gone", "", At(), Found(), listed: "-ta")]);

        var zero = Morphs(reading, 0);
        var gone = Morphs(reading, 1);

        Assert.Empty(zero["spans"]!.AsArray());
        Assert.Empty(gone["spans"]!.AsArray());
        Assert.Null(zero["lexicon"]!["listedForm"]);
        Assert.Equal("-ta", (string)gone["lexicon"]!["listedForm"]!);
        Assert.Equal("", (string)zero["text"]!);
    }

    [Fact]
    public void ADeletedMorphWhoseAnalysisIsMissingStillCarriesItsListedForm()
    {
        var reading = new WordReading([Morph("gone", "", At(), MorphLexicon.NotFound, listed: "-ta"), Morph("zero", "", At(), MorphLexicon.NotFound, listed: null)]);

        var gone = Morphs(reading, 0)["lexicon"]!.AsObject();
        var zero = Morphs(reading, 1)["lexicon"]!.AsObject();

        Assert.Equal("not-found", (string)gone["status"]!);
        Assert.Equal("-ta", (string)gone["listedForm"]!);
        Assert.True(zero.ContainsKey("listedForm"));
        Assert.Null(zero["listedForm"]);
    }

    [Fact]
    public void AnUnplacedMorphHasNullTextAndSpansAndTheReason()
    {
        var node = Morphs(new WordReading([Morph("f", "", new MorphPlace.Unplaced("span_lost_by_rule"))]), 0);

        Assert.Null(node["text"]);
        Assert.Null(node["spans"]);
        Assert.True(node.ContainsKey("spans"));
        Assert.Equal("span_lost_by_rule", (string)node["spanReason"]!);
    }

    [Fact]
    public void AMorphWhosePlaceWasNeverRecordedSaysNothingAboutIt()
    {
        var node = Morphs(new WordReading([Morph("f", "ab", MorphPlace.NotRecorded)]), 0);

        Assert.False(node.ContainsKey("spans"));
        Assert.False(node.ContainsKey("spanReason"));
        Assert.False(node.ContainsKey("text"));
    }

    [Fact]
    public void ADiscontinuousMorphListsEachSpanAndTheUnattributedRunsComeWithTheirReason()
    {
        var reading = new WordReading([Morph("f", "ac", At((0, 1), (2, 3)))], Unattributed: [new UnattributedSpan(1, 2, "inserted_by_rule")]);

        var parse = Json(new RowParse("parsed", "abc", [reading]));
        var reading0 = parse["readings"]!.AsArray()[0]!;

        Assert.Equal([(0, 1), (2, 3)], reading0["morphs"]![0]!["spans"]!.AsArray().Select(span => ((int)span!["start"]!, (int)span["end"]!)));
        var unowned = Assert.Single(reading0["unattributed"]!.AsArray())!;
        Assert.Equal(("inserted_by_rule", 1, 2), ((string)unowned["reason"]!, (int)unowned["start"]!, (int)unowned["end"]!));
        Assert.False(Json(new RowParse("parsed", "abc", [new WordReading([Morph("f", "a", At((0, 1)))])]))["readings"]![0]!.AsObject().ContainsKey("unattributed"));
    }

    [Fact]
    public void LexiconStatusIsFoundOrNotFoundAndNotLoadedHasNoLexiconField()
    {
        var reading = new WordReading([Morph("a", "a", At((0, 1)), MorphLexicon.NotFound), Morph("b", "b", At((1, 2)), Found()), Morph("c", "c", At((2, 3)))]);

        Assert.Equal("not-found", (string)Morphs(reading, 0)["lexicon"]!["status"]!);
        Assert.Equal(["status", "listedForm"], Morphs(reading, 0)["lexicon"]!.AsObject().Select(pair => pair.Key));
        Assert.Equal("found", (string)Morphs(reading, 1)["lexicon"]!["status"]!);
        Assert.Empty(Morphs(reading, 1)["lexicon"]!["senses"]!.AsArray());
        Assert.False(Morphs(reading, 2).ContainsKey("lexicon"));
    }

    [Fact]
    public void SensesCarryGlossesInEachAskedWritingSystemWithNullForAMissingOne()
    {
        var sense = new LexiconSense("s1", new Dictionary<string, string?> { ["en"] = "water", ["fr"] = null, ["de"] = "Wasser" });
        var reading = new WordReading([Morph("a", "a", At((0, 1)), Found(sense))]);

        var glosses = Json(new RowParse("parsed", "a", [reading]), ["fr", "en"])["readings"]![0]!["morphs"]![0]!["lexicon"]!["senses"]![0]!["glosses"]!.AsObject();

        Assert.Equal(["fr", "en"], glosses.Select(pair => pair.Key));
        Assert.Null(glosses["fr"]);
        Assert.Equal("water", (string)glosses["en"]!);
    }

    [Fact]
    public void ACappedWordIsNotCompleteAndAWordNotInTheIndexIsAbsentAndNotComplete()
    {
        Assert.False((bool)Json(new RowParse("capped", "a", []))["complete"]!);
        var absent = Json(RowParse.Of("a", null));
        Assert.Equal("absent", (string)absent["state"]!);
        Assert.False((bool)absent["complete"]!);
        Assert.True((bool)Json(new RowParse("none", "a", []))["complete"]!);
    }

    [Fact]
    public void TheSurfaceIsNfdLowerCaseWhateverFormTheWordWasAskedIn()
    {
        var composed = "கொ".Normalize(NormalizationForm.FormC);

        var parse = RowParse.Of(composed + "A", null);

        Assert.Equal((composed + "a").Normalize(NormalizationForm.FormD), parse.Surface);
        Assert.NotEqual(composed.Length, parse.Surface.Length - 1);
    }

    [Fact]
    public void MorphsStayInMorphemeOrderWhateverTheirSpans()
    {
        var reading = new WordReading([Morph("one", "", At()), Morph("two", "b", At((0, 1))), Morph("three", "", new MorphPlace.Unplaced("x"))]);

        var order = Json(new RowParse("parsed", "b", [reading]))["readings"]![0]!["morphs"]!.AsArray().Select(morph => (string)morph!["msa"]!);

        Assert.Equal(["m-one", "m-two", "m-three"], order);
    }

    [Fact]
    public void ApprovedIsTrueOnlyWhenAReadingWasApproved()
    {
        var approved = new WordReading([Morph("a", "a", At((0, 1)))], Approved: true);
        var unapproved = new WordReading([Morph("b", "b", At((0, 1)))]);

        var readings = Json(new RowParse("parsed", "a", [approved, unapproved]))["readings"]!.AsArray();

        Assert.True((bool)readings[0]!["approved"]!);
        Assert.False((bool)readings[1]!["approved"]!);
        Assert.False(unapproved.Approved);
    }

    [Fact]
    public void RowParseAndMorphPlaceRoundTripThroughProjectionJson()
    {
        var original = new RowParse("parsed", "abc", [new WordReading([
            Morph("f1", "a", At((0, 1)), Found(new LexiconSense("s1", new Dictionary<string, string?> { ["en"] = "go" })), "-a"),
            Morph("f2", "", new MorphPlace.Unplaced("span_lost_by_rule")),
            Morph("f3", "bc", MorphPlace.NotRecorded),
        ], "sig", "sha256:id")]);

        var json = ProjectionJson.Serialize(original);
        var restored = ProjectionJson.Deserialize<RowParse>(json)!;

        Assert.Equal(original.State, restored.State);
        Assert.Equal(original.Surface, restored.Surface);
        Assert.Equal(original.Complete, restored.Complete);
        var reading = Assert.Single(restored.Readings);
        Assert.Equal(("sig", "sha256:id"), (reading.Signature, reading.Identity));
        var placed = Assert.IsType<MorphPlace.Placed>(reading.Morphs[0].Place);
        Assert.Equal([new MorphSpan(0, 1)], placed.Spans);
        Assert.Equal("go", reading.Morphs[0].Lexicon!.Senses![0].GlossIn("en"));
        Assert.Equal("-a", reading.Morphs[0].ListedForm);
        Assert.Equal("span_lost_by_rule", Assert.IsType<MorphPlace.Unplaced>(reading.Morphs[1].Place).Reason);
        Assert.Equal(MorphPlace.NotRecorded, reading.Morphs[2].Place);
    }
}
