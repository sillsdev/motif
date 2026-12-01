using System.Text.Json;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ParserRefusalRegressionTests
{
    [Fact]
    public void InvalidShapeIsRefusedWithItsReasonRatherThanNotParsed()
    {
        var word = new AssessmentWordResult("chats", "skipped", false, "Skipped", 0, "-")
        {
            ProjectStanding = ProjectStanding.Approved,
            Morphology = new ParseWordEvidence("fieldworks-parse-analysis/v1", 0, "chats", 0,
                false, false, true, [], []),
        };

        var row = WordRowProjection.Of(word);

        Assert.Equal(WordRowOutcome.NoParse, row.Outcome);
        Assert.Equal(ParserRefusals.Title, row.Meaning);
        Assert.Contains("phonemes", row.MeaningDetail);
        Assert.Equal("refused", row.MeaningCode);
        Assert.Null(CompareSemantics.FixFirst(CompareWordFacts.Of(word), []));
        Assert.Contains(row.MeaningDetail, AssessmentWordRows.CompletionSummary([word]));
    }

    [Fact]
    public void ZeroRootLookupExplainsNoParseWithoutATerminalAttempt()
    {
        var json = TraceEnvelope.Of("-", """
            {"type":"WordAnalysis","inputShape":"lions","children":[
              {"type":"CompoundingRuleAnalysis","source":"Default Right Head Compounding",
               "outputShape":"s","children":[
                {"type":"LexicalLookup","source":"Morphology","inputShape":"s",
                 "lookupResult":{"completed":true,"matchCount":0,"mode":"lexicon","status":"zeroMatches"},
                 "children":[]}]}]}
            """).Replace("\"word\":\"sagd\"", "\"word\":\"lions\"");

        var response = WordTraceDiagnosticReader.Read(json).Value!;

        Assert.Empty(response.Reading.Attempts);
        Assert.NotEmpty(response.Reading.NoParseReasons);
        Assert.Contains(response.Reading.NoParseReasons, reason => reason.Contains("No lexical root matched 's'"));
        Assert.Contains("No affix-building step was recorded.", response.Reading.NoParseReasons);
    }
}
