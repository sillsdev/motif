using System;
using System.IO;
using System.Linq;
using System.Text;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

public sealed class PanGlossTraceDiagnosticReaderTests
{
    [Fact]
    public void ProducerV3KeepsLookupCompletionAndProducerStepIds()
    {
        var raw = ReadFixture("trace-details-v3-matinlu.json");
        var outcome = SIL.Motif.Commands.Queries.WordTraceQuery.LoadDiagnostic(raw);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(raw, outcome.Value!.DiagnosticJson);
        var steps = Walk(outcome.Value.Reading.Root).ToArray();
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(steps));
        var lookup = json.RootElement.EnumerateArray().First(node => node.GetProperty("Type").GetString() == "LexicalLookup");
        var evidence = lookup.GetProperty("EventEvidence");
        Assert.StartsWith("step-", evidence.GetProperty("ProducerStepId").GetString(), StringComparison.Ordinal);
        Assert.True(evidence.GetProperty("LookupResult").GetProperty("Completed").GetBoolean());
        Assert.Equal("lexicon", evidence.GetProperty("LookupResult").GetProperty("Mode").GetString());
        Assert.All(outcome.Value.Reading.Attempts.Where(attempt => !attempt.Succeeded), attempt => Assert.Null(attempt.StoppedByRule));
    }

    [Theory]
    [InlineData("trace-details-v3-zodut-synthetic.json", "Blocked", "BlockedByEntry", "eVem")]
    [InlineData("trace-details-v3-sipu.json", "TemplateSynthesisOutput", "Slots", "mrVacuous")]
    [InlineData("trace-details-v3-matinlu.json", "Failed", "PartialParseCause", "RemainingRulesInStratum")]
    public void ProducerV3EventEvidenceSurvivesProjection(string fixture, string type, string field, string value)
    {
        var outcome = SIL.Motif.Commands.Queries.WordTraceQuery.LoadDiagnostic(ReadFixture(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var steps = Walk(outcome.Value!.Reading.Root).Where(step => step.Type == type).ToArray();
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(steps));
        Assert.Contains(json.RootElement.EnumerateArray(), step =>
            step.GetProperty("EventEvidence").GetProperty(field).GetRawText().Contains(value, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("trace-details-v3-numobel.json", "mprFeatures", "mpr1")]
    [InlineData("trace-details-v3-kapita.json", "environments", "alternatives")]
    public void TypedRejectionPayloadsSurviveWithoutDisplayStringReconstruction(string fixture, string kind, string operand)
    {
        var outcome = SIL.Motif.Commands.Queries.WordTraceQuery.LoadDiagnostic(ReadFixture(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(Walk(outcome.Value!.Reading.Root)));
        Assert.Contains(json.RootElement.EnumerateArray(), step =>
            step.GetProperty("FailureEvidence") is { ValueKind: System.Text.Json.JsonValueKind.Object } evidence &&
            evidence.GetProperty("Payload") is { ValueKind: System.Text.Json.JsonValueKind.Object } payload &&
            payload.GetProperty("kind").GetString() == kind && payload.GetRawText().Contains(operand, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(8)]
    public void OlderAndFutureDiagnosticSchemaVersionsAreRefused(int version)
    {
        var raw = ReadFixture("trace-details-v3-kumata.json").Replace("\"schemaVersion\":7", $"\"schemaVersion\":{version}", StringComparison.Ordinal);
        var exception = Assert.Throws<PanGlossTraceDiagnosticFormatException>(() => PanGlossTraceDiagnosticReader.Read(raw));
        Assert.Contains("pangloss.trace-details version 7", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherSchemaIdIsRefused()
    {
        var raw = ReadFixture("trace-details-v3-kumata.json").Replace("\"schema\":\"pangloss.trace-details\"", "\"schema\":\"pangloss.other\"", StringComparison.Ordinal);
        var exception = Assert.Throws<PanGlossTraceDiagnosticFormatException>(() => PanGlossTraceDiagnosticReader.Read(raw));
        Assert.Contains("pangloss.trace-details version 7", exception.Message, StringComparison.Ordinal);
    }

    private static System.Collections.Generic.IEnumerable<SIL.Motif.Contract.Responses.TraceStep> Walk(
        SIL.Motif.Contract.Responses.TraceStep root) => new[] { root }.Concat(root.Children.SelectMany(Walk));

    [Fact]
    public void V3ReaderRetainsRawEnvelopeAnalysesCountersOrderAndUnknownFields()
    {
        const string json = "{" +
            "\"schema\":\"pangloss.trace-details\",\"schemaVersion\":7,\"word\":\"sagd\",\"extension\":{\"keep\":true}," +
            "\"search\":{\"completed\":true,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"elapsedNs\":7}," +
            "\"result\":{\"signature\":\"a|b\",\"guessed\":false," +
            "\"analyses\":[{\"morphemes\":\"root+suffix\",\"surface\":\"sagd\"},{\"morphemes\":\"other\",\"surface\":\"sagd\"}]}," +
            "\"categories\":{\"custom\":{\"attempts\":1,\"work\":9,\"outputs\":2,\"notApplied\":3,\"noRoot\":4,\"surfaceMismatch\":5,\"uses\":6,\"timingAvailable\":false,\"selfElapsedNs\":null}}," +
            "\"trace\":{\"type\":\"Successful\",\"subrule\":4,\"children\":[]}}";

        var result = PanGlossTraceDiagnosticReader.Read(json);

        Assert.Equal("pangloss.trace-details 7", result.Format);
        Assert.Equal("sagd", result.Word);
        Assert.Equal(2, result.Analyses.Count);
        Assert.Equal(9, Assert.Single(result.Details.Categories).Work);
        Assert.Equal(4, result.Root!.Subrule);
        Assert.Contains("\"extension\":{\"keep\":true}", result.RawJson, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidShapeIsACompletedDocumentWithAnExplicitInvalidState()
    {
        const string json = "{" +
            "\"schema\":\"pangloss.trace-details\",\"schemaVersion\":7,\"word\":\"bad\"," +
            "\"search\":{\"completed\":true,\"capped\":false,\"timedOut\":false,\"invalidShape\":true,\"elapsedNs\":0}," +
            "\"result\":{\"signature\":\"-\",\"guessed\":false,\"analyses\":[]},\"categories\":{},\"trace\":null}";

        var result = PanGlossTraceDiagnosticReader.Read(json);

        Assert.True(result.Details.InvalidShape);
        Assert.False(result.Details.SearchCompleted);
    }

    [Fact]
    public void V3ReaderKeepsAnalysesSeparateFromTraceAttemptsAndReadsSiblingContext()
    {
        const string json = """
{"schema":"pangloss.trace-details","schemaVersion":7,"word":"sagd","search":{"completed":true,"capped":false,"timedOut":false,"invalidShape":false,"elapsedNs":9},"result":{"signature":"a","guessed":false,"analyses":[{"analysisId":"analysis-0","index":0,"surface":"sagd","projection":{"profile":"pangloss.parse-analysis","status":"available"},"morphs":[{"identity":{"formId":"f1","entryId":"e1","msaId":"m1","quality":"exact"},"form":{"text":"sag","writingSystem":"en","sourceId":"f1"},"headword":{"text":"say"},"gloss":{"text":"say"},"msa":{"category":{"name":"verb","abbreviation":"v"}},"slot":{"name":"past","optional":false},"features":{"status":"recorded"}}]}]},"categories":{},"trace":{"type":"Failed","children":[],"outcome":{"status":"failed","eventType":"surface-mismatch"},"attemptedMorphs":[{"identity":{"formId":"f1"},"form":{"text":"sag"}}],"failureContext":{"status":"recorded","reason":"required feature missing","required":{"tense":"past"},"actual":{"tense":"present"},"environment":"final"},"sourceIdentity":{"kind":"morphologicalRule","id":"rule-1","quality":"exact"}}}
""";

        var document = PanGlossTraceDiagnosticReader.Read(json);

        Assert.Single(document.Analyses);
        Assert.Equal("analysis-0", document.Analyses[0].AnalysisId);
        Assert.Equal("say", document.Analyses[0].Morphs[0].Headword);
        var attempt = Assert.Single(document.Attempts);
        Assert.False(attempt.Succeeded);
        Assert.Equal("required feature missing", attempt.FailureContext);
        Assert.Equal("{\"tense\":\"past\"}", attempt.FailureRequired);
        Assert.Equal("rule-1", attempt.SourceIdentityId);
        Assert.Equal("sag", attempt.Morphs[0].Form);
    }

    [Fact]
    public void EachFailedAttemptNamesTheRuleThatStoppedIt_WithTheMorphsAndFormItHad()
    {
        var outcome = SIL.Motif.Commands.Queries.WordTraceQuery.LoadDiagnostic(ReadFixture("trace-details-v3-matinlu.json"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var failed = outcome.Value!.Reading.Attempts.Where(candidate => !candidate.Succeeded).ToArray();
        Assert.Equal(4, failed.Length);
        Assert.All(failed, candidate => Assert.Equal("PartialParse", candidate.FailureReason));
        var first = failed[0];
        Assert.Null(first.StoppedByRule);
        Assert.Null(first.StoppedByRuleId);
        Assert.Equal("matin", first.Surface);
        Assert.Equal(2, first.Morphs.Count);
        Assert.All(failed, candidate => Assert.Null(candidate.StoppedByRule));
        Assert.Equal(["matin", "tin", "tinlu", "tin"], failed.Select(candidate => candidate.Surface));
        Assert.All(outcome.Value.Reading.Attempts.Where(candidate => candidate.Succeeded), candidate => Assert.Null(candidate.StoppedByRule));
    }

    [Fact]
    public void ProducerV3FixturePreservesAnalysisOrderRawJsonAndAttemptedMorphs()
    {
        var raw = ReadFixture("trace-details-v3-matinlu.json");

        var document = PanGlossTraceDiagnosticReader.Read(raw);

        Assert.Equal("pangloss.trace-details 7", document.Format);
        Assert.Equal(raw, document.RawJson);
        Assert.Equal("matinlu", document.Word);
        Assert.Equal(new[] { "analysis-0", "analysis-1" }, document.Analyses.Select(analysis => analysis.AnalysisId));
        Assert.Equal(new int?[] { 0, 1 }, document.Analyses.Select(analysis => analysis.Index));
        Assert.All(document.Analyses, analysis =>
        {
            Assert.Equal("unavailable", analysis.Availability);
            Assert.Contains("morpheme ordinal 0 has no authoritative source MSA GUID", analysis.ProjectionError, StringComparison.Ordinal);
            Assert.Empty(analysis.Morphs);
        });

        Assert.Contains("\"errorCode\":\"MissingMsa { ordinal: 0 }\"", raw, StringComparison.Ordinal);
        Assert.Equal(6, document.Attempts.Count);
        Assert.Equal("successful", document.Attempts[0].Status);
        Assert.Equal("Successful", document.Attempts[0].EventType);
        Assert.True(document.Attempts[0].Succeeded);
        Assert.Equal(3, document.Attempts[0].Morphs.Count);
        var morph = document.Attempts[0].Morphs[0];
        Assert.Equal(0, morph.MorphemeId);
        Assert.Equal(0, morph.AllomorphId);
        Assert.Null(Assert.Single(morph.SourceFormIds));
        Assert.Equal("unavailable", morph.FeaturesStatus);
        Assert.Null(morph.Features);
        Assert.Contains("\"allomorphId\":0", document.Attempts[0].Morphs[0].Raw.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("failed", document.Attempts[1].Status);
        Assert.Equal("PartialParse", document.Attempts[1].FailureReason);
        Assert.Equal("unavailable", document.Attempts[1].FailureContext);
        Assert.Contains("\"reasonCode\":\"PartialParse\"", document.RawJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ReaderAcceptsTraceDeeperThanDefaultJsonDepth()
    {
        const int depth = 70;
        var trace = new StringBuilder();
        for (var index = 0; index < depth; index++)
            trace.Append("{\"type\":\"Container\",\"children\":[");
        trace.Append("{\"type\":\"Successful\",\"children\":[]}");
        for (var index = 0; index < depth; index++)
            trace.Append("]}");

        var json = "{\"schema\":\"pangloss.trace-details\",\"schemaVersion\":7,\"word\":\"deep\",\"search\":{" +
            "\"completed\":true,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"elapsedNs\":0}," +
            "\"result\":{\"signature\":\"deep\",\"guessed\":false,\"analyses\":[]},\"categories\":{},\"trace\":" +
            trace + "}";

        var document = PanGlossTraceDiagnosticReader.Read(json);
        var node = document.Root;
        for (var index = 0; index < depth; index++)
            node = Assert.Single(node!.Children);

        Assert.NotNull(node);
        Assert.Equal("Successful", node!.Type);
        Assert.Single(document.Attempts);
    }

    [Fact]
    public void MalformedNumericFieldProducesUsefulFormatError()
    {
        const string json = "{" +
            "\"schema\":\"pangloss.trace-details\",\"schemaVersion\":7,\"word\":\"bad\"," +
            "\"search\":{\"completed\":true,\"capped\":false,\"timedOut\":false,\"invalidShape\":false," +
            "\"elapsedNs\":9223372036854775808}," +
            "\"result\":{\"signature\":\"-\",\"guessed\":false,\"analyses\":[]},\"categories\":{},\"trace\":null}";

        var exception = Assert.Throws<PanGlossTraceDiagnosticFormatException>(() =>
            PanGlossTraceDiagnosticReader.Read(json));

        Assert.Contains("invalid field", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownMajorVersionAndMalformedJsonHaveUsefulErrors()
    {
        var unknown = Assert.Throws<PanGlossTraceDiagnosticFormatException>(() =>
            PanGlossTraceDiagnosticReader.Read("{\"schema\":\"pangloss.trace-details\",\"schemaVersion\":9}"));
        Assert.Contains("unsupported", unknown.Message, StringComparison.OrdinalIgnoreCase);

        var malformed = Assert.Throws<PanGlossTraceDiagnosticFormatException>(() =>
            PanGlossTraceDiagnosticReader.Read("{\"schema\":\"pangloss.trace-details\",\"schemaVersion\":7,"));
        Assert.Contains("JSON", malformed.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadFixture(string name) =>
        SIL.Motif.Tests.TestFixtures.TestTraceFixture.Read(Path.Combine(AppContext.BaseDirectory, "TestFixtures", name));
}
