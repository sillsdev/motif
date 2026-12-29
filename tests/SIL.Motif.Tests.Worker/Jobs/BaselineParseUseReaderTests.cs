using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>The Baseline parse a Dry Run reads keeps, per word, every reading's form ids, so a stem's use of two forms shows.</summary>
public sealed class BaselineParseUseReaderTests
{
    private static readonly CanonicalId Stem = CanonicalId.Mint();
    private static readonly CanonicalId First = CanonicalId.Mint();
    private static readonly CanonicalId Second = CanonicalId.Mint();

    private static ParseAnalysis Reading(params CanonicalId[] forms) =>
        new([.. forms.Select(form => new ParseMorph(form.Value, null, null, null))]);

    private static AssessedWord Word(string word, params ParseAnalysis[] readings) =>
        new(word, "Parsed", []) { Morphology = new ParseWordEvidence("s", 0, word, 0, false, false, false, readings, []) };

    [Fact]
    public void AWordWithTwoReadingsKeepsEachReadingsFormsAndAStemKeepsBothFormsAcrossWords()
    {
        var parse = BaselineParseUseReader.From([
            Word("katva", Reading(Stem, First)),
            Word("katppa", Reading(Stem, Second), Reading(Stem, First))]);

        Assert.Equal(["katva", "katppa"], parse.Words!.Select(word => word.Word));
        Assert.Equal([[Stem, First]], parse.Words![0].Readings.Select(reading => reading.Forms.ToArray()));
        Assert.Equal([[Stem, Second], [Stem, First]], parse.Words![1].Readings.Select(reading => reading.Forms.ToArray()));
        var formsOfStem = parse.Words.SelectMany(word => word.Readings).Where(reading => reading.Forms.Contains(Stem))
            .SelectMany(reading => reading.Forms).Where(form => form != Stem).Distinct().ToArray();
        Assert.Equal([First, Second], formsOfStem.OrderBy(form => form == First ? 0 : 1));
    }

    [Fact]
    public void AWordWithoutStoredMorphologyIsLeftOutAndAnUnreadableFormIdIsDropped()
    {
        var parse = BaselineParseUseReader.From([
            new AssessedWord("none", "Failed", []),
            Word("odd", new ParseAnalysis([new ParseMorph("not an id", null, null, null), new ParseMorph(First.Value, null, null, null)]))]);

        var word = Assert.Single(parse.Words!);
        Assert.Equal([First], Assert.Single(word.Readings).Forms);
    }

    [Fact]
    public void AFormTheParserNamesByGuidIsThatObject()
    {
        var form = Stem.ToGuid().ToString("D");

        var parse = BaselineParseUseReader.From(
            [Word("katva", new ParseAnalysis([new ParseMorph(form, null, null, null)]))]);

        Assert.Equal([Stem], Assert.Single(Assert.Single(parse.Words!).Readings).Forms);
    }

    [Fact]
    public void WordsWithoutMorphologyAreCountedAndNoneAtAllMeansNotChecked()
    {
        var some = BaselineParseUseReader.From([new AssessedWord("none", "Failed", []), Word("w", Reading(Stem, First))]);
        Assert.Equal(1, some.Skipped);
        Assert.Single(some.Words!);

        var nothing = BaselineParseUseReader.From([new AssessedWord("none", "Failed", [])]);
        Assert.Null(nothing.Words);
        Assert.Contains("carries stored readings", nothing.Unavailable, StringComparison.Ordinal);
    }

    [Fact]
    public void ADryRunFrozenAtAnotherFolderOfTheSameBaselineStillReadsItsParse()
    {
        var root = MachineScope.Scratch("SIL.Motif.BaselineParseUseReaderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "motif.db"),
                new ProjectLocator(Path.Combine(root, "project.fwdata"), "project-id"),
                MotifSchema.CurrentSchema, new Version(1, 0));
            var baselines = new BaselineRepository(database);
            var token = new BaselineToken("project-id", "sha256:" + new string('1', 64), "projection-v1",
                "2026-08-23T00:00:00Z", "sha256:" + new string('a', 64));
            var now = DateTimeOffset.Parse("2026-08-23T12:00:00Z");
            baselines.Record("workspace", new BaselinePublication(root, Path.Combine(root, "moved.fwdata"), token),
                now, now, TestTextWords.Empty);

            var parse = BaselineParseUseReader.Read(database, baselines, "workspace", token);

            Assert.StartsWith("The project has no Baseline parse yet", parse.Unavailable, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
