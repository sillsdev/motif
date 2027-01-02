using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Checks that newly accepted never-forms are named with their sets and populate gate-policy hold words.</summary>
public sealed class NewlyAcceptedNegativesTests
{
    [Fact]
    public void NewlyAcceptedNegativeWordInTwoSetsNamesBothSetsAndPopulatesGatePolicyHold()
    {
        var sets = new[]
        {
            new ReviewSetBinding("setB", "Set B", "negative", "m1", "e1", "s1", []),
            new ReviewSetBinding("setA", "Set A", "negative", "m2", "e2", "s2", []),
        };
        var accumulator = new ReviewSummaryAccumulator(sets);
        accumulator.Add(new ReviewCaseDelta(
            "case-1", "key-1", "badword", "en",
            NewNoParse: false, NewApprovedLoss: false, NewlyAcceptedNegative: true,
            [], [],
            [
                new ReviewMembership("setB", "m-b", "negative", 1, null, null, []),
                new ReviewMembership("setA", "m-a", "negative", 1, null, null, []),
            ],
            [])
        {
            Before = new ReviewCaseSideFacts(Completion.Complete, false, [], [], [], []),
            After = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
        });

        var facts = accumulator.Snapshot();
        var item = Assert.Single(facts.Negatives.NewlyAccepted!);
        Assert.Equal("badword", item.Word);
        Assert.Equal(["setA", "setB"], item.SetIds);

        var json = JsonSerializer.Serialize(facts.Negatives, ReviewJson.Options);
        using var stream = typeof(ReportView).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.proposal-review-report.schema.json")!;
        var rootSchema = JsonNode.Parse(new StreamReader(stream).ReadToEnd())!.AsObject();
        var defs = rootSchema["$defs"]!.DeepClone();
        var negSchemaNode = rootSchema["$defs"]!["NegativeSummary"]!.DeepClone().AsObject();
        negSchemaNode["$defs"] = defs;
        var schema = JsonSchema.FromText(negSchemaNode.ToJsonString(),
            new BuildOptions { SchemaRegistry = new SchemaRegistry() });
        using var doc = JsonDocument.Parse(json);
        var evaluation = schema.Evaluate(doc.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(evaluation.IsValid, json);

        var summary = new ReviewSummary("No red flags means only 'not bad', never 'good'.", [],
            new IncompleteSummary("Incomplete", 0, 0, new IncompleteSide(0, 0, []), new IncompleteSide(0, 0, []), [], 0),
            new WordformSummary(1, new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), 0, 0),
            new ApprovedSummary(0, 0, 0, 0, 0),
            new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
            new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
            [], facts.Negatives, new ParserWorkChange(),
            new WarningSummary(0, 0, 0), [], new EffectsSummary(null, false), []);

        var report = new ReportView("motif.proposal-review-report", 1, "r1", "d1", DetailLevel.Summary,
            new ReportPins("p", "prop", null, "intent", null, [], "j",
                new BaselineToken("p", "sha256:" + new string('a', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                new CandidatePin("c", null, null), null, [], 0, null, null, new WarningCheckPins(null, null), [], "m", "review-v13"),
            new Freshness(FreshnessRelation.Current, []),
            summary,
            [.. Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Complete, [], 0))],
            [], DetailAvailability.Available, [], null, null, null, []);
        var gate = TrialGateEvaluation.GateOf(
            new AvailableTrialResult(report),
            [],
            new TrialGateEvaluation.GateWords([], [])
            {
                PolicyReason = "Negative set word accepted.",
                PolicyWords = ["badword"],
            });

        var hold = Assert.Single(gate.Holds!, h => h.Kind == TrialHoldKind.GatePolicy);
        Assert.Equal(1, hold.Count);
        Assert.Equal(["badword"], hold.Words);
    }
}
