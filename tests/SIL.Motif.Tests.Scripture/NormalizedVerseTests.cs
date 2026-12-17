using System.Text;
using SIL.Machine.Corpora;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Scripture;
using Xunit;

namespace SIL.Motif.Tests.Scripture;

public sealed class NormalizedVerseTests
{
    private static ScrVers Custom(string name, string table, ScrVers baseVersification)
    {
        using (CorporaUtils.VersificationLock.Lock())
        {
            using var reader = new StringReader(table);
            var versification = Versification.Table.Implementation.Load(reader, "vers.txt", baseVersification, name);
            Versification.Table.Implementation.RemoveAllUnknownVersifications();
            return versification;
        }
    }

    private static SegmentTexts Read(ScrVers versification, bool includeAllText, params (string Id, string Usfm)[] books)
    {
        var stylesheet = new UsfmTokenizer().Stylesheet;
        var corpus = new ScriptureTextCorpus(versification, books.Select(book =>
            (IText)new UsfmMemoryText(stylesheet, new UTF8Encoding(false), book.Id, book.Usfm, versification, includeAllText: includeAllText)));
        return NormalizedVerses.Read(corpus);
    }

    private static string Book(string id, string body) => $"\\id {id}\n\\c 1\n\\p\n{body}";

    private const string ManyToOne = "&MAT 1:2-3 = MAT 1:2\nMAT 1:4 = MAT 1:3\n";

    private static ScrVers Unique(string table, ScrVers baseVersification = null!) =>
        Custom("seg" + Guid.NewGuid().ToString("N"), table, baseVersification ?? ScrVers.English);

    private static string Five => "\\v 1 t1\n\\v 2 t2\n\\v 3 t3\n\\v 4 t4\n\\v 5 t5\n";

    [Fact]
    public void AProjectWithItsOwnVersificationFileGivesItsSegmentsFromSettingsXml()
    {
        using var project = TinyProject.CreateWith(4, ManyToOne, ("41MAT", Book("MAT", Five)));
        var result = NormalizedVerses.Read(new ParatextTextCorpus(project.Folder));
        Assert.Equal(["MAT 1:1", "MAT 1:2", "MAT 1:3", "MAT 1:5"], result.Segments.Select(segment => segment.Id));
        Assert.Equal(["t1", "t2 t3", "t4", "t5"], result.Segments.Select(segment => segment.Text));
        Assert.Equal(["MAT 1:2", "MAT 1:3"], result.Segments[1].From);
        Assert.Empty(result.Unplaced);
    }

    [Fact]
    public void ManySourceVersesOnOneNormalizedVerseJoinInSourceOrder()
    {
        var result = Read(Unique(ManyToOne), false, ("MAT", Book("MAT", Five)));
        Assert.Equal("t2 t3", result.Segments.Single(segment => segment.Id == "MAT 1:2").Text);
        Assert.Empty(result.Unplaced);
    }

    [Theory]
    [InlineData("MAT 1:2 = MAT 1:2\nMAT 1:2 = MAT 1:3\nMAT 1:3 = MAT 1:4\n")]
    [InlineData("MAT 1:2 = MAT 1:2-3\nMAT 1:3 = MAT 1:4\n")]
    [InlineData("&MAT 1:2 = MAT 1:2-3\nMAT 1:3 = MAT 1:4\n")]
    [InlineData("MAT 1:2-3 = MAT 1:2\nMAT 1:4 = MAT 1:3\n")]
    public void NoVerseTextIsLostWhateverTheVersificationFileDoes(string table)
    {
        var result = Read(Unique(table), false, ("MAT", Book("MAT", Five)));
        for (var verse = 1; verse <= 5; verse++)
            Assert.True(result.Segments.Any(segment => segment.Text.Split(' ').Contains($"t{verse}")) ||
                result.Unplaced.Any(text => text.Reference == $"MAT 1:{verse}"), $"The text of verse {verse} is in no Segment and not reported.");
    }

    [Fact]
    public void ARangeOnTheOriginalSideOfAVersificationFileStillGivesOneSegment()
    {
        var versification = Unique("MAT 1:2 = MAT 1:2-3\nMAT 1:3 = MAT 1:4\n");
        Assert.Equal("MAT 1:2", NormalizedVerses.Place(new VerseRef("MAT 1:2", versification), out var reason));
        Assert.Null(reason);
    }

    [Fact]
    public void EnglishAndVulgatePsalmNumberingGiveTheOriginalVerse()
    {
        Assert.Equal("PSA 3:2", NormalizedVerses.Place(new VerseRef("PSA 3:1", ScrVers.English), out _));
        Assert.Equal("PSA 3:1", NormalizedVerses.Place(new VerseRef("PSA 3:1", ScrVers.Vulgate), out _));
        Assert.Equal("PSA 10:1", NormalizedVerses.Place(new VerseRef("PSA 9:22", ScrVers.Vulgate), out _));
        Assert.Equal("PSA 11:1", NormalizedVerses.Place(new VerseRef("PSA 10:1", ScrVers.Vulgate), out _));
        var english = Read(ScrVers.English, false, ("PSA", "\\id PSA\n\\c 3\n\\d\n\\v 1 t1\n\\v 2 t2\n"));
        Assert.Equal(["PSA 3:2", "PSA 3:3"], english.Segments.Select(segment => segment.Id));
    }

    [Fact]
    public void AChapterOverflowGivesTheNextChapterOfTheOriginal()
    {
        Assert.Equal("GEN 32:1", NormalizedVerses.Place(new VerseRef("GEN 31:55", ScrVers.English), out _));
    }

    [Fact]
    public void AnEnglishVerseWithNoOriginalVerseIsReportedByBookAndReasonWithItsFirstReferences()
    {
        var result = ReadRows(("2CO 13:14", "t1"), ("MAT 1:99", "t2"), ("MAT 1:98", "t3"), ("MAT 1:97", "t4"), ("MAT 1:96", "t5"), ("MAT 1:1", "t6"));
        Assert.Equal(["MAT 1:1"], result.Segments.Select(segment => segment.Id));
        var groups = result.Groups(2);
        var corinthians = groups.Single(group => group.Book == "2CO");
        Assert.Equal((NormalizedVerses.VerseNotListed, 1, 2), (corinthians.Reason, corinthians.Verses, corinthians.Characters));
        Assert.Equal(["2CO 13:14"], corinthians.First);
        var matthew = groups.Single(group => group.Book == "MAT");
        Assert.Equal((NormalizedVerses.VerseNotListed, 4, 8), (matthew.Reason, matthew.Verses, matthew.Characters));
        Assert.Equal(["MAT 1:99", "MAT 1:98"], matthew.First);
        Assert.Equal(5, result.Unplaced.Count);
    }

    [Fact]
    public void ABridgeIsOneSegmentOnItsFirstVerse()
    {
        var result = Read(ScrVers.English, false, ("MAT", Book("MAT", "\\v 1-2 t1\n\\v 3 t3\n")));
        Assert.Equal(["MAT 1:1", "MAT 1:2", "MAT 1:3"], result.Segments.Select(segment => segment.Id));
        Assert.Equal(("t1", null), (result.Segments[0].Text, result.Segments[0].MergedInto));
        Assert.Equal(("", "MAT 1:1"), (result.Segments[1].Text, result.Segments[1].MergedInto));
        Assert.Equal(["MAT 1:2"], result.Segments[1].From);
        Assert.Empty(result.Unplaced);
    }

    [Fact]
    public void AnEmptyBridgeAfterAVerseWithTextIsNotMergedIntoThatVerse()
    {
        var result = Read(ScrVers.English, false, ("MAT", Book("MAT", "\\v 1 t1\n\\v 2-3\n\\v 4 t4\n")));
        Assert.Equal(["MAT 1:1", "MAT 1:4"], result.Segments.Select(segment => segment.Id));
        Assert.All(result.Segments, segment => Assert.Null(segment.MergedInto));
    }

    [Fact]
    public void AnEmptyBridgeAtTheStartOfABookIsNotMergedIntoTheLastVerseOfTheBookBefore()
    {
        var result = Read(ScrVers.English, false, ("MAT", Book("MAT", "\\v 1 t1\n")),
            ("MRK", Book("MRK", "\\v 1-2\n\\v 3 t3\n")));
        Assert.Equal(["MAT 1:1", "MRK 1:3"], result.Segments.Select(segment => segment.Id));
        Assert.All(result.Segments, segment => Assert.Null(segment.MergedInto));
    }

    [Fact]
    public void ABridgeWhoseLaterVerseConvertsToTheNextChapterNamesTheSegmentHoldingItsText()
    {
        var result = Read(ScrVers.English, false, ("GEN", "\\id GEN\n\\c 31\n\\p\n\\v 54-55 t\n\\c 32\n\\p\n\\v 2 u\n"));
        Assert.Equal(["GEN 31:54", "GEN 32:1", "GEN 32:3"], result.Segments.Select(segment => segment.Id));
        Assert.Equal(("t", null), (result.Segments[0].Text, result.Segments[0].MergedInto));
        Assert.Equal(("", "GEN 31:54"), (result.Segments[1].Text, result.Segments[1].MergedInto));
        Assert.Equal("u", result.Segments[2].Text);
    }

    [Fact]
    public void VerseParts_AreOneSegmentWithoutAPartLetter()
    {
        var result = Read(ScrVers.English, false, ("MAT", Book("MAT", "\\v 3a ta\n\\v 3b tb\n\\v 4 t4\n")));
        Assert.Equal(["MAT 1:3", "MAT 1:4"], result.Segments.Select(segment => segment.Id));
        Assert.Equal("ta tb", result.Segments[0].Text);
    }

    private static SegmentTexts ReadRows(params (string Reference, string Text)[] rows)
    {
        var books = rows.GroupBy(row => row.Reference[..3]).Select(book => (IText)new MemoryText(book.Key,
            book.Select(row => new TextRow(book.Key, ScriptureRef.Parse(row.Reference, ScrVers.English)) { Segment = [row.Text] })));
        return NormalizedVerses.Read(new ScriptureTextCorpus(ScrVers.English, books));
    }

    [Fact]
    public void VerseZeroWithTextIsReportedNotDropped()
    {
        var result = ReadRows(("MAT 1:0", "intro"), ("MAT 1:1", "t1"));
        Assert.Equal(["MAT 1:1"], result.Segments.Select(segment => segment.Id));
        Assert.Equal(new UnplacedText("MAT 1:0", NormalizedVerses.NoVerseNumber, 5), Assert.Single(result.Unplaced));
    }

    [Fact]
    public void ABookOutsideTheListAndAVerseOutsideItAreReportedWithTheirReason()
    {
        var result = ReadRows(("XXA 1:1", "text"), ("MAT 1:99", "text"), ("MAT 99:1", "text"), ("MAT 1:1", "t1"));
        Assert.Equal(["MAT 1:1"], result.Segments.Select(segment => segment.Id));
        Assert.Equal([("MAT 1:99", NormalizedVerses.VerseNotListed), ("MAT 99:1", NormalizedVerses.VerseNotListed),
            ("XXA 1:1", NormalizedVerses.BookNotListed)], result.Unplaced.Select(text => (text.Reference, text.Reason)));
    }
}
