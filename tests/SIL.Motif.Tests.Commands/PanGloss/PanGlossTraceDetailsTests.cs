using System.Globalization;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

[Trait("MotifTestLevel", "Unit")]
public sealed class PanGlossTraceDetailsTests
{
    private static PanGlossTraceDetails Details(bool capped, bool timedOut, long? parserWork) =>
        new(capped, timedOut, false, ElapsedNs: 1, Guessed: false, Categories: []) { ParserWork = parserWork };

    [Fact]
    public void AWorkLimitStopNamesTheParserWork()
    {
        using var culture = new CultureScope(CultureInfo.GetCultureInfo("en-US"));
        var reason = Details(capped: true, timedOut: false, parserWork: 9_000).LimitStopReason;

        Assert.Equal("The parser stopped at a work or memory limit or its compound depth after 9,000 parser work.", reason);
    }

    [Fact]
    public void AWorkLimitStopWithoutAWorkCountNamesNoCount() =>
        Assert.Equal("The parser stopped at a work or memory limit or its compound depth.",
            Details(capped: true, timedOut: false, parserWork: null).LimitStopReason);

    [Fact]
    public void AZeroWorkCountIsNotPrintedAsMeasuredWork() =>
        Assert.Equal("The parser stopped at a work or memory limit or its compound depth.",
            Details(capped: true, timedOut: false, parserWork: 0).LimitStopReason);

    [Fact]
    public void BothLimitsFiringIsSaidRatherThanNamingOnlyTheWorkLimit() =>
        Assert.Equal("The parser stopped at a work or memory limit or its compound depth, and the time safety net, " +
            "which depends on how fast this computer is, also fired.",
            Details(capped: true, timedOut: true, parserWork: null).LimitStopReason);

    [Fact]
    public void ATimeStopIsTheSafetyNetThatDependsOnThisComputer() =>
        Assert.Equal("The parser stopped at the time safety net, which depends on how fast this computer is.",
            Details(capped: false, timedOut: true, parserWork: 9_000).LimitStopReason);

    [Fact]
    public void ASearchThatNoLimitStoppedHasNoStopReason() =>
        Assert.Null(Details(capped: false, timedOut: false, parserWork: 9_000).LimitStopReason);

    [Theory]
    [InlineData("{\"bad\":true}")]
    [InlineData("[null]")]
    [InlineData("[{\"guess\":\"\",\"matched\":{\"kind\":\"grammar\",\"entryId\":\"e\"},\"stratum\":0,\"reason\":\"matches_listed_stem\"}]")]
    [InlineData("[{\"guess\":\"kkk\",\"matched\":{\"kind\":\"grammar\",\"entryId\":\"\"},\"stratum\":0,\"reason\":\"matches_listed_stem\"}]")]
    public void MalformedRefusedListedStemGuessesInTraceDetailsIsRefused(string value)
    {
        var json = $$"""
            {
              "schema": "{{PanGlossTraceDiagnosticReader.SchemaId}}",
              "schemaVersion": {{PanGlossTraceDiagnosticReader.SchemaVersion}},
              "word": "xkkk",
              "search": { "capped": false, "timedOut": false, "invalidShape": false, "elapsedNs": 1, "completed": true },
              "result": { "signature": "-", "guessed": false, "refusedListedStemGuesses": {{value}} },
              "categories": {},
              "trace": null
            }
            """;

        Assert.Throws<PanGlossTraceDiagnosticFormatException>(() => PanGlossTraceDiagnosticReader.Read(json));
    }
}
