using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The compound member reasons PanGloss records since 0.39.16 (#879). The two productivity captures are unedited
/// <c>pangloss parse --trace-rejections</c> output for the word kibzod on the synthetic grammar
/// <c>pg-parse/tests/data/trace-compound-nonhead.xml</c> with an MPR productivity restriction on the head, or on the non-head,
/// of rule nounNoun. The pattern and syntactic-feature cases are that head capture with its stop event rewritten to the
/// operand shapes of <c>docs/formats/rejection-trace-v1/event-tuples-v1.json</c>, since no released grammar reaches those
/// recorder sites from a parse.
/// </summary>
public sealed class CompoundMemberStopTests
{
    private static string Fixture(string name)
    {
        using var stream = typeof(CompoundMemberStopTests).Assembly.GetManifestResourceStream("WhyLost." + name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static RejectionTraceResponse Project(string jsonl)
    {
        Assert.True(RejectionTraceDocument.TryRead(jsonl, out var document, out var error), error);
        return RejectionTraceProjection.Project(document!, "kibzod", "baseline", 64);
    }

    private static RejectionTraceEvent Stop(RejectionTraceResponse response, string reason) =>
        response.Paths.Select(path => path.EarliestRejection).First(e => e?.Reason == reason)!;

    [Fact]
    public void AHeadWithoutTheProductivityFeatureIsTheRulesStopAndNamesTheFeature()
    {
        var response = Project(Fixture("compound-head-productivity.jsonl"));

        var stop = Stop(response, "head_productivity_features");

        Assert.StartsWith("Compounding rule ", stop.Sentence, StringComparison.Ordinal);
        Assert.Contains(": the head member lacks the MPR features the rule's head productivity restriction requires (requires [",
            stop.Sentence, StringComparison.Ordinal);
        Assert.Contains("; the head has [])", stop.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("observation", stop.Sentence, StringComparison.Ordinal);
        Assert.Equal("[]", stop.Operands["actual"]);
        Assert.StartsWith("[", stop.Operands["required"], StringComparison.Ordinal);
        Assert.Contains("requires [feature:mpr:0]", stop.Sentence, StringComparison.Ordinal);
        Assert.Contains(response.Paths, path => path.Outcome == "rejected" && path.EarliestRejection == stop);
    }

    [Fact]
    public void ANonHeadRootWithoutTheProductivityFeatureIsNamedForItsSubrule()
    {
        var response = Project(Fixture("compound-nonhead-productivity.jsonl"));

        var stop = Stop(response, "nonhead_productivity_features");

        Assert.Contains("(subrule ", stop.Sentence, StringComparison.Ordinal);
        Assert.Contains("a root matching the subrule's first member lacks the MPR features the rule's non-head productivity restriction requires",
            stop.Sentence, StringComparison.Ordinal);
        Assert.EndsWith("This is an observation, not a stop.", stop.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void AnObservedPatternFailureNamesTheMemberTheShapeAndTheSubrule()
    {
        var stop = Stop(Project(Rewrite("nonhead_pattern", "observe", Shape("zod"), withSubrule: true)), "nonhead_pattern");

        Assert.Contains("(subrule ", stop.Sentence, StringComparison.Ordinal);
        Assert.Contains(": the non-head member 'zod' does not match the subrule's non-head pattern.", stop.Sentence, StringComparison.Ordinal);
        Assert.EndsWith("This is an observation, not a stop.", stop.Sentence, StringComparison.Ordinal);
        Assert.Equal("zod", stop.Operands["built"]);
    }

    [Fact]
    public void ARejectedHeadPatternSaysEverySubruleFailedAndNamesTheLastOne()
    {
        // PanGloss's pattern reject carries the last failing subrule as constraint_owner.
        var stop = Stop(Project(Rewrite("head_pattern", "reject", Shape("kib"), withSubrule: true)), "head_pattern");

        Assert.Contains(": no subrule's head pattern matches the head member 'kib'; the last failure was subrule subrule:morphology:1:0.",
            stop.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("observation", stop.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void ARejectedPatternWithoutASubruleStillSaysNoSubruleMatches()
    {
        var stop = Stop(Project(Rewrite("head_pattern", "reject", Shape("kib"), withSubrule: false)), "head_pattern");

        Assert.EndsWith("no subrule's head pattern matches the head member 'kib'.", stop.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnboundRuleAndFeatureAreNamedByKindAndAddressNotByTheirCompiledKey()
    {
        var stop = Stop(Project(Fixture("compound-head-productivity.jsonl")), "head_productivity_features");

        Assert.StartsWith("Compounding rule rule:1: ", stop.Sentence, StringComparison.Ordinal);
        Assert.Contains("(requires [feature:mpr:0];", stop.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("source-bytes", stop.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequiredSyntacticFeatureFailureListsWhatTheRuleRequiredAndTheMemberHad()
    {
        var nested = new JsonObject
        {
            ["domain"] = "syntactic",
            ["path"] = new JsonArray(Ref("feature", "syn:1"), Ref("feature", "syn:2")),
            ["values"] = new JsonArray(Ref("value", "syn:2:a")),
        };
        var held = new JsonObject
        {
            ["domain"] = "syntactic",
            ["path"] = new JsonArray(Ref("feature", "syn:1"), Ref("feature", "syn:2")),
            ["values"] = new JsonArray(Ref("value", "syn:2:b")),
        };
        var operands = new JsonObject
        {
            ["kind"] = "features",
            ["status"] = "captured",
            ["required"] = new JsonArray(Required(nested, 0)),
            ["actual"] = new JsonArray(held),
        };

        var stop = Stop(Project(Rewrite("nonhead_required_syntactic_features", "reject", operands, withSubrule: false)),
            "nonhead_required_syntactic_features");

        Assert.Contains(": the non-head member's features do not unify with the syntactic features the rule requires " +
            "(requires [syn:1/syn:2=syn:2:a]; the member has [syn:1/syn:2=syn:2:b])", stop.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("lacks", stop.Sentence, StringComparison.Ordinal);
        Assert.Equal("[syn:1/syn:2=syn:2:b]", stop.Operands["actual"]);
    }

    [Fact]
    public void ALongFeatureListIsCappedInTheSentenceAndCountsTheRest()
    {
        var required = new JsonArray();
        for (var i = 0; i < 11; i++)
            required.Add(Required(new JsonObject { ["domain"] = "mpr", ["path"] = new JsonArray(Ref("feature", "m" + i)), ["values"] = new JsonArray() }, i));
        var operands = new JsonObject { ["kind"] = "features", ["status"] = "captured", ["required"] = required, ["actual"] = new JsonArray() };

        var stop = Stop(Project(Rewrite("head_productivity_features", "reject", operands, withSubrule: false)), "head_productivity_features");

        Assert.Contains("[m0, m1, m2, m3, m4, m5, m6, m7, and 3 more]", stop.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("m8", stop.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void FeaturesTheTraceGivesNoPathForAreCountedNotPrintedAsAnEmptyRequirement()
    {
        var bare = new JsonObject { ["domain"] = "mpr", ["path"] = new JsonArray(), ["values"] = new JsonArray() };
        var operands = new JsonObject
        {
            ["kind"] = "features", ["status"] = "captured",
            ["required"] = new JsonArray(Required(bare, 0), Required((JsonObject)bare.DeepClone(), 1)), ["actual"] = new JsonArray(),
        };

        var stop = Stop(Project(Rewrite("head_productivity_features", "reject", operands, withSubrule: false)), "head_productivity_features");

        Assert.Contains("(requires [2 the trace gives no name for]; the head has [])", stop.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("requires []", stop.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void ACaptureThatDroppedEventsWarnsThatACompoundReasonMayBeMissing()
    {
        var response = Project(WithCapture(Fixture("compound-head-productivity.jsonl"), 3, ["events"]));

        var note = Assert.Single(response.Notes!, n => n.Contains("compound-rule", StringComparison.Ordinal));
        Assert.Contains("cut off by events", note, StringComparison.Ordinal);
        Assert.Contains("--max-paths 64", note, StringComparison.Ordinal);
        Assert.Contains("--show steps", note, StringComparison.Ordinal);
    }

    [Fact]
    public void ACompleteCaptureAddsNoCompoundCaptureNote()
    {
        var response = Project(Fixture("compound-head-productivity.jsonl"));

        Assert.DoesNotContain(response.Notes!, n => n.Contains("compound-rule", StringComparison.Ordinal));
    }

    private static JsonObject Required(JsonObject feature, int order) => new()
    {
        ["feature"] = feature, ["polarity"] = "required", ["order"] = order, ["group"] = null,
    };

    private static string WithCapture(string jsonl, int omitted, string[] truncatedBy)
    {
        var lines = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var node = JsonNode.Parse(lines[i])!;
            if (node["type"]?.GetValue<string>() != "word_end") continue;
            node["capture"]!["omittedEvents"] = new JsonObject { ["accuracy"] = "exact", ["value"] = omitted };
            node["capture"]!["truncatedBy"] = new JsonArray(truncatedBy.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
            lines[i] = node.ToJsonString();
        }
        return string.Join('\n', lines);
    }

    [Fact]
    public void TheFallbackSentenceOfEveryCompoundMemberReasonNamesTheCompoundingRule()
    {
        foreach (var reason in new[] { "head_pattern", "nonhead_pattern", "head_required_syntactic_features",
                     "nonhead_required_syntactic_features", "head_productivity_features", "nonhead_productivity_features" })
            Assert.Contains("compounding rule", RejectionTraceSentences.For(reason, "reject"), StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject Shape(string built) => new()
    {
        ["kind"] = "shape", ["status"] = "captured", ["requested"] = null,
        ["built"] = new JsonObject { ["kind"] = "pattern", ["value"] = built },
    };

    private static JsonObject Ref(string kind, string key) => new() { ["kind"] = kind, ["key"] = key };

    /// <summary>The head capture with its compounding stop rewritten to the given reason and operands.</summary>
    private static string Rewrite(string reason, string kind, JsonObject operands, bool withSubrule)
    {
        var lines = Fixture("compound-head-productivity.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var subrule = lines.Select(l => JsonNode.Parse(l)!).First(n => n["object"]?["kind"]?.GetValue<string>() == "subrule")
            ["object"]!["key"]!.GetValue<string>();
        var extra = new List<string>();
        foreach (var feature in new[] { "feature", "value" })
            extra.Add(new JsonObject
            {
                ["type"] = "mapping", ["row"] = 0,
                ["object"] = new JsonObject
                {
                    ["kind"] = feature, ["key"] = feature == "feature" ? "syn:1" : "syn:1:a", ["quality"] = "synthetic",
                    ["bindingStatus"] = "unavailable", ["sources"] = new JsonArray(),
                },
            }.ToJsonString());
        for (var i = 0; i < lines.Count; i++)
        {
            var node = JsonNode.Parse(lines[i])!;
            if (node["reason"]?.GetValue<string>() != "head_productivity_features") continue;
            lines.InsertRange(i, extra);
            i += extra.Count;
            node["reason"] = reason;
            node["kind"] = kind;
            node["operands"] = operands.DeepClone();
            var refs = (JsonArray)node["objectRefs"]!;
            if (withSubrule) refs.Add(new JsonObject { ["kind"] = "subrule", ["key"] = subrule, ["role"] = "constraint_owner" });
            lines[i] = node.ToJsonString();
        }
        return string.Join('\n', lines);
    }
}
