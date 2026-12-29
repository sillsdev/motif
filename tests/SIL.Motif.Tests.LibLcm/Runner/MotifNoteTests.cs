using System.Text;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Runner;

public sealed class MotifNoteTests
{
    private static readonly DateTimeOffset SampleTime = new(2026, 4, 15, 9, 30, 45, TimeSpan.Zero);
    private static readonly Guid FormGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid MsaGuid = Guid.Parse("22222222-3333-4444-5555-666666666666");
    private static readonly Guid InflGuid = Guid.Parse("33333333-4444-5555-6666-777777777777");

    [Fact]
    public void FormatAndParseRoundTripEveryFieldInWireOrder()
    {
        var reading = new ParseAnalysis([
            new ParseMorph(FormGuid.ToString(), MsaGuid.ToString(), InflGuid.ToString(), "suf"),
        ]);
        var entry = new MotifNoteEntry(
            "ka\u00e9",
            MotifTagKind.Withdrawn,
            ByAgent: true,
            SampleTime,
            reading,
            IntendedForm: "ka\u00e8",
            Reason: "Superseded",
            Place: "ch 2:4",
            HasSentence: true,
            SentencePicked: true);

        var text = MotifNote.Format(entry);
        var expectedReading =
            $"allomorph={CanonicalId.FromGuid(FormGuid).Value} " +
            $"msa={CanonicalId.FromGuid(MsaGuid).Value} " +
            $"inflType={CanonicalId.FromGuid(InflGuid).Value} guessed=suf";
        Assert.Equal(string.Join('\n',
        [
            "Motif decision",
            "Word: ka\u00e9",
            "Decision: withdrawn",
            "Decided by: an agent",
            "When: 2026-04-15T09:30:45Z",
            "Reading: " + expectedReading,
            "Takes back: Motif's evaluation of this reading, if it still stands",
            "Intended form: ka\u00e8",
            "Reason: Superseded",
            "Place: ch 2:4",
            "Sentence: picked by Motif",
        ]), text);

        var parsed = Assert.IsType<ParsedMotifNote>(MotifNote.Parse(text));
        Assert.Equal("ka\u00e9", parsed.Word);
        Assert.Equal("withdrawn", parsed.DecisionName);
        Assert.Equal(MotifTagKind.Withdrawn, parsed.Decision);
        Assert.Equal(MotifNote.AgentDecider, parsed.DecidedBy);
        Assert.True(parsed.ByAgent);
        Assert.Equal("2026-04-15T09:30:45Z", parsed.WhenText);
        Assert.Equal(SampleTime, parsed.When);
        Assert.Equal(expectedReading, parsed.Reading);
        Assert.Equal("Motif's evaluation of this reading, if it still stands", parsed.TakesBack);
        Assert.Equal("ka\u00e8", parsed.IntendedForm);
        Assert.Equal("Superseded", parsed.Reason);
        Assert.Equal("ch 2:4", parsed.Place);
        Assert.Equal("picked by Motif", parsed.Sentence);
    }

    [Fact]
    public void FormatWithoutOptionalFieldsEmitsPersonAndOmitsTakesBack()
    {
        var text = MotifNote.Format(new MotifNoteEntry(
            "mutu", MotifTagKind.Misspelled, ByAgent: false, SampleTime, HasSentence: true, SentencePicked: false));

        var parsed = Assert.IsType<ParsedMotifNote>(MotifNote.Parse(text));
        Assert.False(parsed.ByAgent);
        Assert.Equal(MotifNote.PersonDecider, parsed.DecidedBy);
        Assert.Null(parsed.Reading);
        Assert.Null(parsed.TakesBack);
        Assert.Null(parsed.IntendedForm);
        Assert.Null(parsed.Reason);
        Assert.Null(parsed.Place);
        Assert.Equal("read by the decider", parsed.Sentence);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Word: mutu\nDecision: non-word\nDecided by: a person\nWhen: 2026-04-15T09:30:45Z")]
    [InlineData("Other header\nWord: mutu")]
    public void ParseAndIdentityRejectNonMotifNotes(string? note)
    {
        Assert.Null(MotifNote.Parse(note));
        Assert.Null(MotifNote.Identity(note));
    }

    [Fact]
    public void ControlCharactersAndLineSeparatorsCannotInjectFieldLines()
    {
        var text = MotifNote.Format(new MotifNoteEntry(
            "mutu\r\nDecided by: a person",
            MotifTagKind.NonWord,
            ByAgent: true,
            SampleTime,
            Reason: "why\u2028Decided by: a person\u2029\u0007end"));

        var parsed = Assert.IsType<ParsedMotifNote>(MotifNote.Parse(text));
        Assert.True(parsed.ByAgent);
        Assert.Equal("mutu  Decided by: a person", parsed.Word);
        Assert.Equal("why Decided by: a person  end", parsed.Reason);
    }

    [Fact]
    public void ParseUsesTheFirstLineForEachFieldName()
    {
        var note = string.Join('\u2028',
        [
            MotifNote.FirstLine,
            "Word: first",
            "Word: second",
            "Decision: non-word",
            "Decision: numeral",
            "Decided by: an agent",
            "Decided by: a person",
            "When: 2026-04-15T09:30:45Z",
        ]);

        var parsed = Assert.IsType<ParsedMotifNote>(MotifNote.Parse(note));
        Assert.Equal("first", parsed.Word);
        Assert.Equal(MotifTagKind.NonWord, parsed.Decision);
        Assert.True(parsed.ByAgent);
    }

    [Fact]
    public void IdentityKeyAndOwnershipNormalizeUnicodeAndDistinguishTimeAndPresence()
    {
        var nfc = MotifNote.Parse(MotifNote.Format(new MotifNoteEntry(
            " e\u0301cole ", MotifTagKind.ForeignWord, false, SampleTime, Reason: "first")))!;
        var nfd = MotifNote.Parse(MotifNote.Format(new MotifNoteEntry(
            "\u00e9cole", MotifTagKind.ForeignWord, false, SampleTime.AddDays(2), Reason: "second", Place: "p1")))!;

        Assert.True(nfc.HasSameOwner(nfd));
        Assert.NotEqual(nfc.IdentityKey(), nfd.IdentityKey());

        var sameTime = MotifNote.Parse(MotifNote.Format(new MotifNoteEntry(
            "\u00e9cole", MotifTagKind.ForeignWord, false, SampleTime, Reason: "other")))!;
        Assert.Equal(nfc.IdentityKey(), sameTime.IdentityKey());

        var emptyIntended = MotifNote.Parse(MotifNote.Format(new MotifNoteEntry(
            "mutu", MotifTagKind.Misspelled, false, SampleTime, IntendedForm: "")))!;
        var noIntended = MotifNote.Parse(MotifNote.Format(new MotifNoteEntry(
            "mutu", MotifTagKind.Misspelled, false, SampleTime, IntendedForm: null)))!;
        Assert.Equal(emptyIntended.IdentityKey(), noIntended.IdentityKey());
        Assert.False(emptyIntended.HasSameOwner(noIntended));
    }

    [Fact]
    public void ReadingSignatureNormalizesAndTimeRejectsInvalidText()
    {
        var reading = new ParseAnalysis([new ParseMorph(FormGuid.ToString(), null, null, " \u00e9\n ")]);
        Assert.Equal(
            $"allomorph={CanonicalId.FromGuid(FormGuid).Value} guessed= \u00e9".Normalize(NormalizationForm.FormD),
            MotifNote.ReadingSignature(reading));
        Assert.Equal(SampleTime, MotifNote.Time(MotifNote.FormatTime(SampleTime)));
        Assert.Null(MotifNote.Time("2026-04-15 09:30:45"));
    }

    [Fact]
    public void FindDecisionsTextsFindsSlotsPastGapsAndIsolatesSources()
    {
        var first = MotifTextComposer.TextIdentity("alpha", 1);
        var fourth = MotifTextComposer.TextIdentity("alpha", 4);
        var other = MotifTextComposer.TextIdentity("beta", 2);
        var beyondPadding = MotifTextComposer.TextIdentity("alpha", 1004);
        var known = new HashSet<CanonicalId>(CanonicalId.ByGuid) { first, fourth, other };

        var alpha = MotifNote.FindDecisionsTexts("alpha", known);
        Assert.Equal([new DecisionsTextSlot(1, first), new DecisionsTextSlot(4, fourth)], alpha);
        Assert.Equal([new DecisionsTextSlot(2, other)], MotifNote.FindDecisionsTexts("beta", known));
        Assert.Empty(MotifNote.FindDecisionsTexts("gamma", known));

        known.Add(beyondPadding);
        Assert.Equal([1, 4, 1004], MotifNote.FindDecisionsTexts("alpha", known).Select(slot => slot.Number));
        Assert.Equal([1, 4], MotifNote.FindDecisionsTexts("alpha", knownTextCount: 0, known.Contains)
            .Select(slot => slot.Number));
    }

    [Fact]
    public void MotifTagsOfNameRoundTripsEveryKind()
    {
        foreach (var kind in Enum.GetValues<MotifTagKind>())
            Assert.Equal(kind, MotifTags.OfName(MotifTags.NameOf(kind)));
        Assert.Null(MotifTags.OfName(null));
        Assert.Null(MotifTags.OfName("unknown"));
    }
}
