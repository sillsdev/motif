using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class TraceEvidenceBoundaryTests
{
    [Theory]
    [InlineData("missingCount")]
    [InlineData("unboundCount")]
    [InlineData("incomplete")]
    [InlineData("invalidShape")]
    [InlineData("parsed")]
    public void SavedEmptyCountCannotReplaceUnknownIncompleteInvalidOrSuccessfulEvidence(string state)
    {
        var json = JsonNode.Parse(state == "parsed" ? TraceEnvelope.AnalysisRecords()
            : TraceEnvelope.Of("-", null, capped: state == "incomplete", invalidShape: state == "invalidShape"))!;
        var token = new SIL.Motif.Contract.Baselines.BaselineToken("project", "sha256:" + new string('a', 64),
            "7", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        var capture = new TraceHostCapture("project", "grammar", null, token.BundleDigest,
            DateTimeOffset.UnixEpoch, null, [])
        {
            Baseline = state == "unboundCount" ? null : new TraceBaselineSource(token,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "Saved source"),
            LexiconEntryCount = state == "missingCount" ? null : 0,
        };
        json["hostCapture"] = JsonSerializer.SerializeToNode(capture,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        var result = WordTraceQuery.LoadDiagnostic(json.ToJsonString());

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.DoesNotContain(result.Value!.Reading.NoParseReasons, reason => reason.Contains("lexicon has 0 entries"));
        if (state == "invalidShape")
            Assert.Equal([ParserRefusals.InvalidShape.Reason], result.Value.Reading.NoParseReasons);
        if (state == "parsed") Assert.True(result.Value.Parsed);
    }

    [Fact]
    public void AFoundStemIsNotExplainedAwayByZeroLookupsInOtherStrata()
    {
        var response = WordTraceQuery.LoadDiagnostic(TraceEnvelope.Of("-", """
            {"type":"WordAnalysis","inputShape":"baya","children":[
              {"type":"LexicalLookup","source":"Morphology","inputShape":"baya",
               "lookupResult":{"completed":true,"matchCount":1,"mode":"lexicon","status":"matches"},"children":[]},
              {"type":"StratumSynthesisOutput","source":"Morphology","inputShape":"baya",
               "failureReason":"PartialParse","partialParseCause":"ApplicableTemplatesNotApplied","children":[]},
              {"type":"LexicalLookup","source":"Surface","inputShape":"baya",
               "lookupResult":{"completed":true,"matchCount":0,"mode":"lexicon","status":"zeroMatches"},"children":[]}]}
            """)).Value!;

        Assert.Empty(response.Reading.Attempts);
        Assert.DoesNotContain(response.Reading.NoParseReasons, reason => reason.Contains("No lexical root matched"));
        Assert.Contains(response.Reading.NoParseReasons, reason => reason.Contains("applicable affix template was not applied"));
    }

    [Fact]
    public void RequiredSlotAndSurfaceMismatchDisplayTheirRecordedOperands()
    {
        var reading = Read("""
            {"type":"WordAnalysis","children":[
              {"type":"TemplateSynthesisOutput","source":"Adjective template","slots":[
                {"name":"Class prefix","status":"RequiredUnfilled","slotIndex":0}],"children":[]},
              {"type":"Failed","failureReason":"SurfaceFormMismatch","failureContext":{
                "status":"captured","kind":"surfaceMismatch","source":"rejection-owner",
                "required":"nbaya","actual":"m+?baya"},"children":[]}]}
            """);

        var details = string.Join("\n", Walk(reading.Root).SelectMany(TraceEvidenceDisplay.Details));
        Assert.Contains("Required template slot 'Class prefix' was not filled.", details);
        Assert.Contains("Requested surface: 'nbaya'; built surface: 'm+?baya'.", details);
        var recorded = details.Split('\n').Where(line => line.StartsWith("Recorded template slot: ", StringComparison.Ordinal)).Select(line => line["Recorded template slot: ".Length..]).Single();
        JsonAssert.HasMember(recorded, "status", "RequiredUnfilled");
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, Assert.Single(reading.Attempts).ExplanationAvailability);
    }

    [Theory]
    [InlineData("step-11")]
    [InlineData("step-12")]
    public void UnavailableCompoundCauseCannotBecomeARecordedExplanation(string producerId)
    {
        var reading = Fixture("kumata");
        var step = Walk(reading.Root).Single(item => item.EventEvidence?.ProducerStepId == producerId);
        Assert.Equal("Pattern", step.FailureReason);
        Assert.Equal("owner-payload-not-captured", step.FailureEvidence!.UnavailableReason);
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, step.ExplanationAvailability);
        Assert.Null(step.ReasonExplanation);
        var summarized = TraceReadingBuilder.Build(reading.Word, reading.Root,
            [new TraceCandidate([], false, null, null, [step])], []);
        var summary = Assert.Single(summarized.RulesOnBestPath);
        Assert.Equal("Explanation not recorded (reason code: Pattern).", summary.Explanation);
    }

    [Fact]
    public void RequiredCoOccurrenceRetainsItsPolarityWithoutAProhibitionExplanation()
    {
        var reading = Fixture("tarona-required");
        var attempt = Assert.Single(reading.Attempts, item => item.FailureReason == "MorphemeCoOccurrenceRules");
        var payload = attempt.FailureEvidence!.Payload!.Value;
        Assert.True(payload.GetProperty("require").GetBoolean());
        Assert.Equal("mrEmph", payload.GetProperty("constraintOwner").GetProperty("id").GetString());
        Assert.Equal("mrPast", payload.GetProperty("others")[0].GetProperty("id").GetString());
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, attempt.ExplanationAvailability);
        Assert.Null(attempt.Explanation);
        Assert.Null(attempt.Steps.Last().ReasonExplanation);
        Assert.Null(Assert.Single(reading.StopGroups, group => group.ReasonCode == "MorphemeCoOccurrenceRules").Explanation);
        Assert.Contains(payload.GetRawText(), string.Join("\n", TraceEvidenceDisplay.Details(attempt.Steps.Last())),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("captured", "Owner explanation", TraceEvidenceAvailability.Recorded)]
    [InlineData("unavailable", "Owner explanation", TraceEvidenceAvailability.NotRecorded)]
    [InlineData("captured", "Consumer explanation", TraceEvidenceAvailability.NotRecorded)]
    public void OnlyAnAvailableOwnersExplanationCountsAsRecorded(string status, string text, TraceEvidenceAvailability expected)
    {
        var evidence = new TraceFailureEvidence("decisionGate", "owner", "Pattern", status, null,
            "Owner explanation", null, null, null);
        var step = new TraceStep("Failed", null, null, null, "Pattern", [])
            { ReasonExplanation = text, FailureEvidence = evidence };
        var attempt = new TraceCandidate([], false, "Pattern", text, [step]) { FailureEvidence = evidence };
        Assert.Equal(expected, step.ExplanationAvailability);
        Assert.Equal(expected, attempt.ExplanationAvailability);
    }

    [Fact]
    public void CapturedOwnerReasonIsUsedByTheStepAttemptAndSummary()
    {
        var reading = Read("""
            {"type":"Failed","failureReason":"Pattern","failureContext":{
              "status":"captured","source":"rejection-owner","reasonCode":"Pattern",
              "reason":"Owner explanation"},"children":[]}
            """);
        Assert.Equal("Owner explanation", reading.Root.ReasonExplanation);
        Assert.Equal("Owner explanation", Assert.Single(reading.Attempts).Explanation);
        Assert.Equal("Owner explanation", Assert.Single(reading.StopGroups).Explanation);
    }

    private static WordTraceReading Fixture(string name) => WordTraceQuery.LoadDiagnostic(
        SIL.Motif.Tests.TestFixtures.TestTraceFixture.Read(System.IO.Path.Combine(AppContext.BaseDirectory,
            "TestFixtures", $"trace-details-v3-{name}.json"))).Value!.Reading;

    private static System.Collections.Generic.IEnumerable<TraceStep> Walk(TraceStep step) =>
        new[] { step }.Concat(step.Children.SelectMany(Walk));

    [Fact]
    public void SeveralSiblingRejectionsRemainContextRatherThanTerminalCauses()
    {
        var reading = Read("""
            {"type":"WordAnalysis","children":[
              {"type":"MorphologicalRuleSynthesis","source":"first","failureReason":"Pattern","children":[]},
              {"type":"MorphologicalRuleSynthesis","source":"second","failureReason":"RequiredMprFeatures","children":[]},
              {"type":"Failed","failureReason":"PartialParse","failureContext":{
                "status":"available","reasonCode":"PartialParse","actual":"terminal actual"},"children":[]}]}
            """);
        var attempt = Assert.Single(reading.Attempts);
        Assert.Equal("PartialParse", attempt.FailureReason);
        Assert.Equal("terminal actual", attempt.FailureActual);
        Assert.Null(attempt.StoppedByRule);
        Assert.Null(Assert.Single(reading.StopGroups).RuleRefId);
        Assert.Equal(["WordAnalysis", "Failed"], attempt.Steps.Select(step => step.Type));
        Assert.Equal(["Pattern", "RequiredMprFeatures"], TraceTreeContextRange.Resolve(reading.Root, attempt.TreeContext).Select(step => step.FailureReason));
        Assert.Null(attempt.Explanation);
    }

    [Fact]
    public void ZodutFamilyReplacementRetainsTheReplacementAndPartialSearch()
    {
        var json = SIL.Motif.Tests.TestFixtures.TestTraceFixture.Read(System.IO.Path.Combine(AppContext.BaseDirectory,
            "TestFixtures", "trace-details-v3-zodut-synthetic.json"));
        var document = PanGlossTraceDiagnosticReader.Read(json);
        var response = WordTraceQuery.LoadDiagnostic(json).Value!;
        Assert.Equal(2, document.Attempts.Count);
        Assert.Equal(2, response.Reading.Attempts.Count);
        Assert.All(response.Reading.Attempts, attempt => Assert.False(attempt.Succeeded));
        var blocked = Assert.Single(Walk(response.Reading.Root), step => step.Type == "Blocked");
        Assert.Equal("past2", blocked.Source);
        Assert.Equal("vem", blocked.Output);
        Assert.Null(blocked.FailureReason);
        Assert.Equal("LexicalFamilyReplacement", blocked.EventEvidence!.BlockReason);
        Assert.Equal("eVem", blocked.EventEvidence.BlockedByEntry!.Id);
        Assert.Contains(response.Reading.Attempts, attempt => attempt.Surface == "vem");
        Assert.Empty(response.Reading.Analyses);
        Assert.Equal(json, response.DiagnosticJson);

        static System.Collections.Generic.IEnumerable<TraceStep> Walk(TraceStep step) =>
            new[] { step }.Concat(step.Children.SelectMany(Walk));
    }

    [Fact]
    public void RuleStatusesDoNotCreateTerminalAttempts()
    {
        var reading = Read("""
            {"type":"WordAnalysis","children":[
              {"type":"MorphologicalRuleSynthesis","outcome":{"status":"successful"},"children":[]},
              {"type":"PhonologicalRuleSynthesis","outcome":{"status":"failed"},"children":[]},
              {"type":"Blocked","outcome":{"status":"blocked"},"children":[]}]}
            """);
        Assert.Empty(reading.Attempts);
        Assert.Equal(3, reading.Root.Children.Count);
    }

    [Fact]
    public void InterleavedSourceAnalysesRetainIndexesAndDifferentProjectionEvidence()
    {
        var reading = WordTraceQuery.LoadDiagnostic(TraceEnvelope.AnalysisRecords()).Value!.Reading;
        Assert.Equal(["a0", "b1", "a2"], reading.Analyses.Select(analysis => analysis.AnalysisId));
        Assert.Equal([8, 4, 9], reading.Analyses.Select(analysis => analysis.Index));
        Assert.Equal(["A|word", "B|word", "A|word"], reading.Analyses.Select(analysis => analysis.Signature));
        Assert.Equal([0, 2], reading.LogicalAnalyses[0].SourcePositions);
        Assert.Equal([1], reading.LogicalAnalyses[1].SourcePositions);
        var roundTrip = ProjectionJson.Deserialize<WordTraceReading>(ProjectionJson.Serialize(reading))!;
        Assert.Equal(ProjectionJson.Serialize(reading), ProjectionJson.Serialize(roundTrip));
    }

    [Fact]
    public void MissingAndUnknownReasonsHaveTypedAvailabilityWithoutInventedExplanations()
    {
        var missing = WordTraceQuery.LoadDiagnostic(TraceEnvelope.Of("", "{\"type\":\"Failed\",\"children\":[]}")).Value!;
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, missing.Reading.Root.ReasonAvailability);
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, missing.Reading.Root.RejectionDetailsAvailability);
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, missing.GrammarSourceAvailability);
        var unknown = Read("""
            {"type":"Failed","failureReason":"FutureReason","failureContext":{
              "status":"unavailable","unavailableReason":"not-captured","reasonCode":"FutureReason"},"children":[]}
            """);
        Assert.Equal("FutureReason", unknown.Root.FailureReason);
        Assert.Equal(TraceEvidenceAvailability.Recorded, unknown.Root.ReasonAvailability);
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, unknown.Root.ExplanationAvailability);
        Assert.Equal(TraceEvidenceAvailability.NotRecorded, unknown.Root.RejectionDetailsAvailability);
        Assert.Equal("not-captured", unknown.Root.FailureEvidence!.UnavailableReason);
        Assert.Null(Assert.Single(unknown.Attempts).Explanation);
    }

    [Fact]
    public void InterruptedSearchKeepsProgressWithoutFabricatingATerminalAttempt()
    {
        var response = WordTraceQuery.LoadDiagnostic(TraceEnvelope.Of("", TraceEnvelope.InterruptedTree, capped: true)).Value!;
        Assert.False(response.Complete);
        Assert.Empty(response.Reading.Attempts);
        Assert.Equal("word", Assert.Single(response.Reading.Root.Children).Output);
        Assert.Empty(response.Reading.RulesOnBestPath);
        Assert.Empty(response.Reading.Analyses);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    public void EqualRenderingsRequireExactMorphologyEvidence(bool available, int summaries)
    {
        var reading = WordTraceQuery.LoadDiagnostic(TraceEnvelope.AnalysisRecords(equalRendering: true, available)).Value!.Reading;
        Assert.Equal(summaries, reading.LogicalAnalyses.Count);
        Assert.Equal(3, reading.Analyses.Count);
        Assert.Equal(available ? "ROOT|word" : "|word", reading.Analyses[1].Signature);
        Assert.Equal([1], reading.LogicalAnalyses[1].SourcePositions);
        if (!available) Assert.All(reading.LogicalAnalyses, summary => Assert.Single(summary.SourcePositions));
    }

    [Fact]
    public void InterleavedUnavailableProjectionKeepsItsOwnEvidenceAndDoesNotCompact()
    {
        var input = JsonNode.Parse(TraceEnvelope.AnalysisRecords())!;
        input["result"]!["analyses"]![2]!["projection"] = new JsonObject
        {
            ["status"] = "unavailable", ["error"] = "third projection failed", ["errorCode"] = "ThirdError",
        };
        var reading = WordTraceQuery.LoadDiagnostic(input.ToJsonString()).Value!.Reading;
        Assert.Equal(3, reading.LogicalAnalyses.Count);
        Assert.Equal("a2", reading.Analyses[2].AnalysisId);
        Assert.Equal(9, reading.Analyses[2].Index);
        Assert.Equal("ThirdError", reading.Analyses[2].ProjectionErrorCode);
        Assert.Equal("third projection failed", reading.Analyses[2].ProjectionError);
        Assert.Equal("available", reading.Analyses[0].ProjectionStatus);
    }

    [Theory]
    [InlineData("formId")]
    [InlineData("msaId")]
    [InlineData("inflTypeId")]
    public void EveryAuthoredMorphologyDiscriminatorParticipatesInEquality(string field)
    {
        var input = JsonNode.Parse(TraceEnvelope.AnalysisRecords())!;
        input["result"]!["analyses"]![2]!["morphs"]![0]!["identity"]![field] = "00000000-0000-0000-0000-000000000099";
        var reading = WordTraceQuery.LoadDiagnostic(input.ToJsonString()).Value!.Reading;
        Assert.Equal(3, reading.LogicalAnalyses.Count);
        Assert.All(reading.LogicalAnalyses, summary => Assert.Single(summary.SourcePositions));
    }

    [Fact]
    public void ThousandSiblingBranchesRetainEveryAddressWithLinearContextRepresentation()
    {
        static WordTraceReading Broad(int count)
        {
            var branches = string.Join(",", Enumerable.Range(0, count).Select(index =>
                $"{{\"type\":\"MorphologicalRuleSynthesis\",\"source\":\"rule-{index}\",\"children\":[{{\"type\":\"Failed\",\"failureReason\":\"PartialParse\",\"children\":[]}}]}}"));
            return Read("{\"type\":\"WordAnalysis\",\"children\":[" + branches + "]}");
        }
        var small = Broad(500);
        var large = Broad(1000);
        Assert.True(ProjectionJson.Serialize(large).Length < 2.1 * ProjectionJson.Serialize(small).Length);
        Assert.Equal(1000, large.Root.Children.Count);
        Assert.Equal(999, large.Attempts.Sum(attempt => attempt.TreeContext.Count));
        for (var index = 0; index < 1000; index++)
        {
            var branch = large.Root.Children[index];
            Assert.Equal($"0.{index}", branch.StepId);
            Assert.Equal($"0.{index}.0", Assert.Single(branch.Children).StepId);
            if (index == 0) Assert.Empty(large.Attempts[index].TreeContext);
            else Assert.Equal(new TraceTreeContextRange("0", index), Assert.Single(large.Attempts[index].TreeContext));
        }
        Assert.Equal(large.Root.Children.Take(999), TraceTreeContextRange.Resolve(large.Root, large.Attempts[999].TreeContext));
    }

    private static WordTraceReading Read(string tree) =>
        WordTraceQuery.LoadDiagnostic(TraceEnvelope.Of("", tree)).Value!.Reading;
}
