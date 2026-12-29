using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The mapping of PanGloss's rejection trace onto Motif's response. Each acceptance-row shape (a completed lookup
/// beside an unapplied template, an accepted sister, a requested-versus-built surface, a returned competing reading,
/// two distinct outputs) is built from synthetic GUIDs, never from a language's data.
/// </summary>
public sealed class RejectionTraceTests
{
    private const string Build = "b0b0";
    private const string Hash = "h1";
    private static string Key(string kind, string tail) => $"{Build}:snapshot-semantic-sha256-v1:{Hash}:{kind}:{tail}";
    private static string G(int n) => $"00000000-0000-0000-0000-{n:x12}";
    private static string Canon(int n) => ToCanonical(Guid.Parse(G(n)));

    // Independent of CanonicalId: big-endian bytes of the textual GUID, base64url without padding.
    private static string ToCanonical(Guid guid)
    {
        var hex = guid.ToString("N");
        var bytes = Enumerable.Range(0, 16).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class Trace
    {
        public readonly List<JsonObject> Records = [];
        public string Status = "complete";
        public string SearchStatus = "complete";
        public string[] StopReasons = [];
        public JsonObject? WorkCap;

        public Trace Add(JsonObject record) { Records.Add(record); return this; }

        public Trace Authored(string kind, int guid) => Add(new JsonObject
        {
            ["type"] = "mapping", ["row"] = 0,
            ["object"] = new JsonObject
            {
                ["kind"] = kind, ["key"] = G(guid), ["quality"] = "authored", ["bindingStatus"] = "exact",
                ["sources"] = new JsonArray(new JsonObject
                    { ["guid"] = G(guid), ["kind"] = kind, ["ordinal"] = 0, ["relation"] = "authored" }),
            },
        });

        public Trace Structural(string kind, string tail) => Add(new JsonObject
        {
            ["type"] = "mapping", ["row"] = 0,
            ["object"] = new JsonObject
            {
                ["kind"] = kind, ["key"] = Key(kind, tail), ["quality"] = "synthetic", ["bindingStatus"] = "structural",
                ["sources"] = new JsonArray(),
            },
        });

        public Trace Allomorph(string tail, int form, int entry, int msa) => Add(new JsonObject
        {
            ["type"] = "mapping", ["row"] = 0,
            ["object"] = new JsonObject
            {
                ["kind"] = "allomorph", ["key"] = Key("allomorph", tail), ["quality"] = "compiled",
                ["bindingStatus"] = "exact",
                ["sources"] = new JsonArray(
                    Source("form", form, "form_part"), Source("entry", entry, "owning_entry"), Source("msa", msa, "msa")),
            },
        });

        public Trace Path(int id, string outcome, int? firstReject = null, int? outputId = null, int? parent = 0) => Add(new JsonObject
        {
            ["type"] = "path", ["row"] = 0, ["pathId"] = id, ["outcome"] = outcome, ["depth"] = parent is null ? 0 : 1,
            ["parentPathId"] = parent, ["parentStatus"] = parent is null ? "root" : "retained",
            ["firstRejectEventId"] = firstReject, ["outputId"] = outputId,
            ["outputStatus"] = outputId is null ? "not_applicable" : "retained",
        });

        public Trace Event(int id, int path, string kind, string stage, string reason, JsonNode operands,
            params (string Role, string Kind, string Key)[] refs) => Add(new JsonObject
        {
            ["type"] = "event", ["row"] = 0, ["eventId"] = id, ["pathId"] = path, ["direction"] = "analysis",
            ["kind"] = kind, ["stage"] = stage, ["reason"] = reason, ["operands"] = operands,
            ["objectRefs"] = new JsonArray(refs.Select(r => (JsonNode)new JsonObject
                { ["role"] = r.Role, ["kind"] = r.Kind, ["key"] = r.Key }).ToArray()),
        });

        public Trace Output(int id, string surface, params (int Entry, int Msa, int Form)[] morphs) => Add(new JsonObject
        {
            ["type"] = "output", ["row"] = 0, ["outputId"] = id, ["surface"] = surface, ["rootIndex"] = 0,
            ["projection"] = "exact",
            ["morphs"] = new JsonArray(morphs.Select(m => (JsonNode)new JsonObject
            {
                ["kind"] = "authored", ["senseResolution"] = "unique_association",
                ["associatedSenseGuids"] = new JsonArray(G(900 + m.Entry)),
                ["entry"] = new JsonObject { ["kind"] = "entry", ["key"] = G(m.Entry) },
                ["msa"] = new JsonObject { ["kind"] = "msa", ["key"] = G(m.Msa) },
                ["forms"] = new JsonArray(new JsonObject { ["kind"] = "form", ["key"] = G(m.Form) }),
            }).ToArray()),
        });

        public PanGlossOutcome.Completed Completed(int outputs = 0, string word = "w")
        {
            var header = new JsonObject
            {
                ["type"] = "header", ["schema"] = "pangloss.diagnostic", ["schemaVersion"] = 3, ["mode"] = "lineage",
                ["parserVersion"] = "0.27.0", ["parserBuild"] = Build,
                ["grammar"] = new JsonObject { ["hash"] = Hash, ["semantics"] = "snapshot-semantic-sha256-v1" },
            };
            if (WorkCap is not null) header["searchOptions"] = new JsonObject { ["workCap"] = WorkCap };
            var wordEnd = new JsonObject
            {
                ["type"] = "word_end", ["row"] = 0,
                ["search"] = new JsonObject
                {
                    ["status"] = SearchStatus, ["outputCensus"] = "complete", ["outputCount"] = outputs,
                    ["workUnits"] = 10, ["stopReasons"] = new JsonArray(StopReasons.Select(r => (JsonNode)r).ToArray()),
                    ["error"] = null,
                },
                ["capture"] = new JsonObject
                {
                    ["coverage"] = "lineage", ["truncatedBy"] = new JsonArray(),
                    ["omittedPaths"] = Count(), ["omittedEvents"] = Count(), ["omittedOutputs"] = Count(),
                    ["omittedInputs"] = Count(),
                },
            };
            var footer = new JsonObject { ["type"] = "footer", ["status"] = Status, ["error"] = null };
            var lines = new[] { header }.Concat(Records).Append(wordEnd).Append(footer).Select(r => r.ToJsonString());
            return new PanGlossOutcome.Completed(string.Join('\n', lines) + "\n", string.Empty, TimeSpan.Zero);
        }

        private static JsonObject Count() => new() { ["value"] = 0, ["accuracy"] = "exact" };

        private static JsonObject Source(string kind, int guid, string relation) =>
            new() { ["guid"] = G(guid), ["kind"] = kind, ["ordinal"] = 0, ["relation"] = relation };
    }

    private static JsonObject Lookup(int count) => new()
        { ["kind"] = "lookup", ["status"] = "captured", ["materializedCount"] = count, ["root"] = null };

    private static RejectionTraceResponse Project(PanGlossOutcome outcome, int maxPaths = 16)
    {
        var result = RejectionTraceQuery.Shape(outcome, "p", "w", maxPaths, "baseline");
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }

    [Fact]
    public void ACompletedLookupBesideAnUnappliedTemplateStaysTwoIndependentWitnesses()
    {
        var trace = new Trace()
            .Authored("template", 14).Allomorph("a0", 31, 30, 32)
            .Structural("stratum", "0")
            .Path(0, "intermediate", parent: null)
            .Path(1, "observed", firstReject: 0)
            .Event(0, 1, "observe", "lookup", "lookup_completed", Lookup(1), ("subject", "stratum", Key("stratum", "0")),
                ("candidate", "allomorph", Key("allomorph", "a0")))
            .Path(2, "rejected", firstReject: 1)
            .Event(1, 2, "reject", "completion", "applicable_templates_not_applied",
                new JsonObject { ["kind"] = "template_slot", ["status"] = "captured", ["clause"] = "applicable" },
                ("subject", "stratum", Key("stratum", "0")), ("tested_template", "template", G(14)));

        var response = Project(trace.Completed());

        Assert.Equal(2, response.Paths.Count);
        var observed = response.Paths.Single(p => p.Outcome == "observed");
        Assert.Equal("observed", observed.Attribution);
        Assert.Equal("lookup_completed", observed.EarliestRejection!.Reason);
        Assert.EndsWith("This is an observation, not a stop.", observed.Sentence, StringComparison.Ordinal);
        var rejected = response.Paths.Single(p => p.Outcome == "rejected");
        Assert.Equal("applicable_templates_not_applied", rejected.EarliestRejection!.Reason);
        Assert.Equal("rejected", rejected.Attribution);
        var template = Assert.Single(rejected.EarliestRejection.Related).Object;
        Assert.Equal(Canon(14), Assert.Single(template.Ids).Id);
        Assert.True(template.Resolved);
    }

    [Fact]
    public void AnAcceptedSisterNamesItsMorphsByCanonicalId()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Path(1, "accepted", outputId: 0)
            .Authored("entry", 30).Authored("msa", 32).Authored("form", 31)
            .Authored("entry", 40).Authored("msa", 42).Authored("form", 41)
            .Output(0, "hangutun", (30, 32, 31), (40, 42, 41));

        var response = Project(trace.Completed(outputs: 1));

        var output = Assert.Single(response.Outputs);
        Assert.Equal("hangutun", output.Surface);
        Assert.Equal([Canon(30), Canon(40)], output.Morphs.Select(m => m.Entry!.Ids.Single().Id));
        Assert.Equal([Canon(32), Canon(42)], output.Morphs.Select(m => m.Msa!.Ids.Single().Id));
        Assert.Equal("accepted", Assert.Single(response.Paths).Attribution);
        Assert.Equal(0, response.Paths[0].OutputId);
    }

    [Fact]
    public void ARequestedVersusBuiltSurfaceKeepsBothShapes()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Structural("stratum", "1")
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "surface", "surface_mismatch",
                new JsonObject
                {
                    ["kind"] = "shape", ["status"] = "captured", ["requested"] = "apusun",
                    ["built"] = new JsonObject { ["value"] = "apsun", ["kind"] = "literal" },
                }, ("subject", "stratum", Key("stratum", "1")));

        var rejection = Project(trace.Completed()).Paths.Single().EarliestRejection!;

        Assert.Equal("apusun", rejection.Operands["requested"]);
        Assert.Equal("apsun", rejection.Operands["built"]);
        Assert.Contains("differs from the surface requested", rejection.Sentence);
    }

    [Fact]
    public void AReturnedCompetingReadingSitsBesideTheRejectedPaths()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Path(1, "accepted", outputId: 0)
            .Authored("entry", 50).Authored("msa", 52).Authored("form", 51).Output(0, "kinabuhi", (50, 52, 51))
            .Structural("stratum", "0").Path(2, "rejected", firstReject: 0)
            .Event(0, 2, "reject", "lookup", "lookup_no_seed", Lookup(0), ("subject", "stratum", Key("stratum", "0")));

        var response = Project(trace.Completed(outputs: 1));

        Assert.Single(response.Outputs);
        Assert.Contains(response.Paths, p => p.Attribution == "accepted");
        Assert.Contains(response.Paths, p => p.Attribution == "rejected");
        Assert.Contains(response.Notes, n => n.Contains("has outputs"));
    }

    [Fact]
    public void TwoDistinctOutputsStaySeparate()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null)
            .Path(1, "accepted", outputId: 0).Path(2, "accepted", outputId: 1)
            .Authored("entry", 60).Authored("msa", 62).Authored("form", 61)
            .Authored("entry", 70).Authored("msa", 72).Authored("form", 71)
            .Output(0, "mbako", (60, 62, 61)).Output(1, "mbako", (70, 72, 71));

        var response = Project(trace.Completed(outputs: 2));

        Assert.Equal([0, 1], response.Outputs.Select(o => o.OutputId));
        Assert.NotEqual(response.Outputs[0].Morphs[0].Entry!.Ids[0].Id, response.Outputs[1].Morphs[0].Entry!.Ids[0].Id);
    }

    [Fact]
    public void AnUnboundObjectRendersAsUnknownWithItsCompiledKey()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Structural("stratum", "0")
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "lookup", "lookup_no_seed", Lookup(0), ("subject", "stratum", Key("stratum", "0")));

        var subject = Project(trace.Completed()).Paths.Single().EarliestRejection!.Subject;

        Assert.False(subject.Resolved);
        Assert.Empty(subject.Ids);
        Assert.StartsWith("unknown:", subject.Unknown);
        Assert.Equal(Key("stratum", "0"), subject.Key);
    }

    [Fact]
    public void AnAllomorphWithOnlyRelatedLinksIsNotResolvedAsItself()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null)
            .Add(new JsonObject
            {
                ["type"] = "mapping", ["row"] = 0,
                ["object"] = new JsonObject
                {
                    ["kind"] = "allomorph", ["key"] = Key("allomorph", "z"), ["quality"] = "compiled",
                    ["bindingStatus"] = "exact",
                    ["sources"] = new JsonArray(new JsonObject
                        { ["guid"] = G(5), ["kind"] = "entry", ["ordinal"] = 0, ["relation"] = "owning_entry" }),
                },
            })
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "validity", "bound_root", new JsonObject { ["kind"] = "none", ["status"] = "captured" },
                ("subject", "allomorph", Key("allomorph", "z")));

        var subject = Project(trace.Completed()).Paths.Single().EarliestRejection!.Subject;

        Assert.False(subject.Resolved);
        Assert.False(Assert.Single(subject.Ids).IsSubject);
        Assert.Contains("related", subject.Unknown);
    }

    [Fact]
    public void ARejectedPathWithoutARetainedEventIsUnknownNotInvented()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Path(1, "rejected");

        var path = Project(trace.Completed()).Paths.Single();

        Assert.Equal("unknown", path.Attribution);
        Assert.Contains("kept no terminal event", path.Unknown);
        Assert.Null(path.EarliestRejection);
    }

    [Fact]
    public void AWordWithManyPathsIsBoundedAndSaysWhatWasLeftOut()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Structural("stratum", "0");
        for (var i = 0; i < 40; i++)
        {
            trace.Path(i + 1, "rejected", firstReject: i)
                .Event(i, i + 1, "reject", "lookup", "lookup_no_seed", Lookup(0), ("subject", "stratum", Key("stratum", "0")));
        }

        var response = Project(trace.Completed(), maxPaths: 16);

        Assert.Equal(16, response.Paths.Count);
        Assert.Equal(40, response.Bound.TerminalPathsRetained);
        Assert.Equal(24, response.Bound.PathsOmittedByCap);
        Assert.True(response.Bound.Truncated);
        Assert.Equal(Enumerable.Range(1, 16), response.Paths.Select(p => p.PathId));
    }

    [Fact]
    public void OutputPreviewsAreCapped()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Authored("entry", 1).Authored("msa", 2).Authored("form", 3);
        for (var i = 0; i < 70; i++) trace.Output(i, "w" + i, (1, 2, 3));

        var response = Project(trace.Completed(outputs: 70));

        Assert.Equal(RejectionTraceLimits.OutputPreviewCap, response.Outputs.Count);
        Assert.Equal(6, response.Bound.OutputsOmittedByCap);
    }

    [Fact]
    public void AnIncompleteSearchSaysAPathWithoutAStopIsNotADeadEnd()
    {
        var trace = new Trace { SearchStatus = "stopped" }.Path(0, "intermediate", parent: null).Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "budget", new JsonObject { ["kind"] = "none", ["status"] = "captured" });

        var response = Project(trace.Completed());

        Assert.Equal("stopped", response.Search.Status);
        Assert.Contains(response.Notes, n => n.Contains("not a proven dead end"));
    }

    [Fact]
    public void AFinishedWordReportsTheWorkItUsedAgainstTheLimit()
    {
        var projected = Project(new Trace().Path(0, "accepted").Completed());
        var response = projected with { Search = projected.Search with { WorkUnits = 5_000_000 } };
        Assert.False(response.Search.WorkLimitReached);

        var bounded = RejectionTraceQuery.WithLimitNote(response,
            new ResolvedWorkLimit(SIL.Motif.Contract.Assess.ParserWorkLimit.Default, "default"));
        Assert.Contains("Traced: used 25% of the work limit.", bounded.Notes);
        Assert.DoesNotContain(bounded.Notes, n => n.Contains("work units") && n.StartsWith("Traced:", StringComparison.Ordinal));

        var unbounded = RejectionTraceQuery.WithLimitNote(response,
            new ResolvedWorkLimit(SIL.Motif.Contract.Assess.ParserWorkLimit.Unbounded, "config"));
        Assert.DoesNotContain(unbounded.Notes, n => n.StartsWith("Traced:", StringComparison.Ordinal));
    }

    [Fact]
    public void TraceJsonAndTextCarryNoWorkCountForAFinishedOrAStoppedWord()
    {
        var finished = Project(new Trace { WorkCap = new JsonObject { ["state"] = "bounded", ["value"] = 40 } }
            .Path(0, "accepted").Completed());
        var stopped = Project(new Trace
        {
            SearchStatus = "stopped", StopReasons = ["work_limit"],
            WorkCap = new JsonObject { ["state"] = "bounded", ["value"] = 2000 },
        }.Path(0, "intermediate", parent: null).Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "budget", new JsonObject { ["kind"] = "none", ["status"] = "captured" }).Completed());
        foreach (var response in new[] { finished, stopped })
        {
            var json = SIL.Motif.Contract.Responses.ProjectionJson.Serialize(response);
            Assert.DoesNotContain("workUnits", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("work units", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("work units", response.Search.Description, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(25d, finished.Search.WorkLimitUsedPercent);
        JsonAssert.HasMember(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(finished), "workLimitUsedPercent", 25);
    }

    [Fact]
    public void AWordWithNoReportedWorkAddsNoWorkNote()
    {
        var response = Project(new Trace().Path(0, "accepted").Completed()) with
            { Search = Project(new Trace().Path(0, "accepted").Completed()).Search with { WorkUnits = null } };
        var noted = RejectionTraceQuery.WithLimitNote(response,
            new ResolvedWorkLimit(SIL.Motif.Contract.Assess.ParserWorkLimit.Default, "default"));
        Assert.DoesNotContain(noted.Notes, n => n.StartsWith("Traced:", StringComparison.Ordinal));
    }

    [Fact]
    public void AWordStoppedAtTheWorkLimitSaysSoWithAPercentAndNoCount()
    {
        var trace = new Trace
        {
            SearchStatus = "stopped", StopReasons = ["work_limit"],
            WorkCap = new JsonObject { ["state"] = "bounded", ["value"] = 2000 },
        }.Path(0, "intermediate", parent: null).Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "budget", new JsonObject { ["kind"] = "none", ["status"] = "captured" });

        var response = Project(trace.Completed());

        Assert.True(response.Search.WorkLimitReached);
        Assert.Equal("work limit reached (used 100% of the work limit)", response.Search.Description);
        Assert.Equal(new RejectionTraceWorkCap("bounded", 2000), response.Search.WorkCap);
        Assert.Contains(response.Notes, n => n.Contains("stopped this word at its work limit"));
    }

    [Fact]
    public void AWorkLimitStopWithNoRecordedLimitStillGivesNoCount()
    {
        var trace = new Trace { SearchStatus = "stopped", StopReasons = ["work_limit"] }.Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "budget", new JsonObject { ["kind"] = "none", ["status"] = "captured" });

        var response = Project(trace.Completed());

        Assert.Null(response.Search.WorkCap);
        Assert.Equal("work limit reached (used 100% of the work limit)", response.Search.Description);
    }

    [Fact]
    public void ASearchStoppedForAnotherReasonIsNotCalledAWorkLimit()
    {
        var response = Project(new Trace { SearchStatus = "stopped", StopReasons = ["time_limit"] }
            .Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "budget", new JsonObject { ["kind"] = "none", ["status"] = "captured" }).Completed());

        Assert.False(response.Search.WorkLimitReached);
        Assert.Equal("search stopped (time_limit)", response.Search.Description);
    }

    [Fact]
    public void ACompleteSearchStillSaysSearchComplete()
    {
        var response = Project(new Trace().Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "budget", new JsonObject { ["kind"] = "none", ["status"] = "captured" }).Completed());

        Assert.Equal("search complete", response.Search.Description);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void APathCapOutsideOneToSixtyFourIsATypedRefusal(int cap)
    {
        var result = RejectionTraceQuery.Parse(new ParseTraceRequest("p", "word", null, cap));

        Assert.Equal(RefusalCodes.ExplainPathsInvalid, result.Refusal!.Code);
    }

    [Theory]
    [InlineData("-3")]
    [InlineData("many")]
    [InlineData("99999999999")]
    public void ANonNumericOrOutOfRangeCapTextIsTheTypedRefusalNotUsage(string text)
    {
        var result = RejectionTraceQuery.InvalidCap(text);

        Assert.Equal(RefusalCodes.ExplainPathsInvalid, result.Refusal!.Code);
        Assert.Contains(text, result.Refusal.Message);
    }

    [Fact]
    public void AMultipleBindingWithSeveralSubjectIdsIsUnknownNotResolved()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null)
            .Add(new JsonObject
            {
                ["type"] = "mapping", ["row"] = 0,
                ["object"] = new JsonObject
                {
                    ["kind"] = "allomorph", ["key"] = Key("allomorph", "m"), ["quality"] = "compiled",
                    ["bindingStatus"] = "multiple",
                    ["sources"] = new JsonArray(
                        new JsonObject { ["guid"] = G(5), ["kind"] = "allomorph", ["ordinal"] = 0, ["relation"] = "form_part" },
                        new JsonObject { ["guid"] = G(6), ["kind"] = "allomorph", ["ordinal"] = 1, ["relation"] = "form_part" }),
                },
            })
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "validity", "bound_root", new JsonObject { ["kind"] = "none", ["status"] = "captured" },
                ("subject", "allomorph", Key("allomorph", "m")));

        var subject = Project(trace.Completed()).Paths.Single().EarliestRejection!.Subject;

        Assert.False(subject.Resolved);
        Assert.Equal(2, subject.Ids.Count);
        Assert.StartsWith("unknown:", subject.Unknown);
    }

    [Fact]
    public void ARevisionDigestAtIsATypedRefusalNotAGuess()
    {
        var result = RejectionTraceQuery.Parse(new ParseTraceRequest("p", "w", "sha256:abc"), parserPath: null);

        Assert.Equal(RefusalCodes.ExplainPathsUnsupported, result.Refusal!.Code);
    }

    [Fact]
    public void ATypedParserErrorBecomesACaptureRefusalWithItsCode()
    {
        var refused = new PanGlossOutcome.Refused(2,
            "PANGLOSS_DIAGNOSTIC_ERROR {\"code\":\"bad_request\",\"message\":\"--trace-max-depth must be in 1..=256\"}\n",
            string.Empty, "pangloss parse exited 2");

        var result = RejectionTraceQuery.Shape(refused, "p", "w", 16, "baseline");

        Assert.Equal(RefusalCodes.ExplainPathsCaptureRefused, result.Refusal!.Code);
        Assert.Equal("bad_request", result.Refusal.Facts!["parserCode"]);
        Assert.Contains("--trace-max-depth", result.Refusal.Message);
    }

    [Fact]
    public void AnUnknownSchemaRecordTypeOrMissingFooterFailsVisibly()
    {
        var good = new Trace().Path(0, "intermediate", parent: null).Completed().Output;
        var wrongSchema = new PanGlossOutcome.Completed(good.Replace("\"schemaVersion\":3", "\"schemaVersion\":4"), "", TimeSpan.Zero);
        var unknownType = new PanGlossOutcome.Completed(good.Replace("\"type\":\"path\"", "\"type\":\"surprise\""), "", TimeSpan.Zero);
        var lines = good.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var noFooter = new PanGlossOutcome.Completed(string.Join('\n', lines.Take(lines.Length - 1)), "", TimeSpan.Zero);

        foreach (var outcome in new[] { wrongSchema, unknownType, noFooter })
            Assert.Equal(RefusalCodes.ExplainPathsMalformed,
                RejectionTraceQuery.Shape(outcome, "p", "w", 16, "baseline").Refusal!.Code);
    }

    [Fact]
    public void ARefusedFooterIsACaptureLimitRefusal()
    {
        var result = RejectionTraceQuery.Shape(new Trace { Status = "refused" }.Completed(), "p", "w", 16, "baseline");

        Assert.Equal(RefusalCodes.ExplainPathsCaptureLimit, result.Refusal!.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ANonPositiveWordTimeoutIsRefusedBeforeCallingTheParser(int timeoutMs)
    {
        var result = RejectionTraceQuery.Parse(new ParseTraceRequest("p", "word", WordTimeoutMs: timeoutMs));

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ExplainPathsInvalid, result.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, result.Refusal.Reason);
    }

    [Fact]
    public void TheTypedRefusalsAreInTheClosedCatalog()
    {
        foreach (var code in new[]
        {
            RefusalCodes.ExplainPathsInvalid, RefusalCodes.ExplainPathsUnsupported,
            RefusalCodes.ExplainPathsCaptureRefused, RefusalCodes.ExplainPathsMalformed,
            RefusalCodes.ExplainPathsCaptureLimit,
        })
            Assert.True(RefusalCatalog.Specs.ContainsKey(code), code);
    }

    private static JsonObject Unmet(params (int Environment, string Side)[] unmet) => new()
    {
        ["kind"] = "environment_unmet", ["status"] = "captured", ["span"] = null,
        ["unmet"] = new JsonArray(unmet.Select(u => (JsonNode)new JsonObject
        {
            ["environment"] = new JsonObject { ["kind"] = "environment", ["key"] = G(u.Environment) },
            ["side"] = u.Side,
        }).ToArray()),
    };

    private static JsonObject NoOperands() => new() { ["kind"] = "none", ["status"] = "captured" };

    private static Trace EnvironmentUnmetTrace(params (int Environment, string Side)[] unmet) => new Trace()
        .Path(0, "intermediate", parent: null).Allomorph("a0", 0x111, 0x100, 0x102)
        .Authored("environment", 17).Authored("environment", 18)
        .Path(1, "rejected", firstReject: 0)
        .Event(0, 1, "reject", "validity", "environment_unmet", Unmet(unmet), ("subject", "allomorph", Key("allomorph", "a0")));

    [Fact]
    public void AnUnmetEnvironmentNamesTheAllomorphTheEnvironmentAndTheFailingSide()
    {
        var response = Project(EnvironmentUnmetTrace((17, "left")).Completed());

        var stop = response.Paths.Single().EarliestRejection!;
        Assert.Equal("environment_unmet", stop.Reason);
        var unmet = Assert.Single(stop.Unmet!);
        Assert.Equal("left", unmet.Side);
        Assert.Equal(Canon(17), unmet.Environment.Ids.Single().Id);
        Assert.Equal($"Allomorph {Canon(0x111)}: environment {Canon(17)} unmet on the left.", stop.Sentence);
        Assert.Equal(stop.Sentence, response.Paths.Single().Sentence);
    }

    [Fact]
    public void SeveralUnmetEnvironmentsListEachWithItsSideAndABothSideReadsLeftAndRight()
    {
        var response = Project(EnvironmentUnmetTrace((17, "right"), (18, "both")).Completed());

        var stop = response.Paths.Single().EarliestRejection!;
        Assert.Equal(["right", "both"], stop.Unmet!.Select(u => u.Side));
        Assert.Contains($"environment {Canon(17)} unmet on the right; environment {Canon(18)} unmet on the left and right", stop.Sentence);
    }

    [Fact]
    public void UnmetEnvironmentsAreCappedAndTheOmissionIsCounted()
    {
        var many = Enumerable.Range(0, RejectionTraceLimits.UnmetEnvironmentCap + 3).Select(_ => (17, "left")).ToArray();

        var stop = Project(EnvironmentUnmetTrace(many).Completed()).Paths.Single().EarliestRejection!;

        Assert.Equal(RejectionTraceLimits.UnmetEnvironmentCap, stop.Unmet!.Count);
        Assert.Equal(3, stop.UnmetOmitted);
        Assert.EndsWith("; and 3 more.", stop.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void ACutPathNamesItsCeilingAndSaysTheGrammarDidNotRejectIt()
    {
        var trace = new Trace { SearchStatus = "stopped", StopReasons = ["work_limit"] }.Path(0, "intermediate", parent: null)
            .Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "path_cap", NoOperands());

        var path = Project(trace.Completed()).Paths.Single();

        Assert.Equal("cut", path.Outcome);
        Assert.Equal("cut", path.Attribution);
        Assert.Equal("path_cap", path.EarliestRejection!.Reason);
        Assert.Contains("the grammar did not reject it", path.Sentence);
    }

    [Fact]
    public void ACutUnattributedPathIsShownPlainlyAsABugIndicator()
    {
        var trace = new Trace { SearchStatus = "stopped", StopReasons = ["work_limit"] }.Path(0, "intermediate", parent: null)
            .Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "cut_unattributed", NoOperands());

        var response = Project(trace.Completed());

        Assert.StartsWith("BUG INDICATOR", response.Paths.Single().Sentence, StringComparison.Ordinal);
        Assert.Contains(response.Notes, n => n.StartsWith("BUG INDICATOR", StringComparison.Ordinal));
    }

    [Fact]
    public void APathRouteIsSurfacedAndAnUnconstrainedPathHasNone()
    {
        var trace = new Trace().Path(0, "intermediate", parent: null).Authored("category", 20)
            .Path(1, "observed", firstReject: 0)
            .Event(0, 1, "observe", "template", "template_ineligible", NoOperands())
            .Path(2, "rejected", firstReject: 1)
            .Event(1, 2, "reject", "lookup", "lookup_no_seed", NoOperands());
        trace.Records.Single(r => r["pathId"]?.GetValue<int>() == 1 && r["type"]!.GetValue<string>() == "path")["route"] =
            new JsonObject
            {
                ["names"] = new JsonArray("Noun"),
                ["values"] = new JsonArray(new JsonObject { ["kind"] = "category", ["key"] = G(20) }),
            };

        var paths = Project(trace.Completed()).Paths;

        var route = paths.Single(p => p.PathId == 1).Route!;
        Assert.Equal(["Noun"], route.Names);
        Assert.Equal(Canon(20), Assert.Single(route.Values).Ids.Single().Id);
        Assert.Null(paths.Single(p => p.PathId == 2).Route);
    }

    [Fact]
    public void AnObservedPathWithNoEventIsUnknownAndCalledAParserBug()
    {
        var path = Project(new Trace().Path(0, "intermediate", parent: null).Path(1, "observed").Completed()).Paths.Single();

        Assert.Equal("unknown", path.Attribution);
        Assert.Contains("does not allow", path.Unknown);
    }

    [Fact]
    public void AVersion2CaptureIsRefusedClearlyAndNotRead()
    {
        var completed = new Trace().Path(0, "accepted").Completed();
        var old = completed with { Output = completed.Output.Replace("\"schemaVersion\":3", "\"schemaVersion\":2") };

        var result = RejectionTraceQuery.Shape(old, "p", "w", 16, "baseline");

        Assert.False(result.Succeeded);
        Assert.Contains("version 2, not pangloss.diagnostic 3", result.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("update PanGloss and Motif together", result.Refusal.Message, StringComparison.Ordinal);
    }

    private static WhyNotResponse Expected(string report)
    {
        Assert.True(WhyNotWireSpec.TryParse("sal", out var candidate, out var parseError), parseError);
        Assert.True(WhyNotProjection.TryProject(report, "w", "baseline", [candidate!],
            ["no_morph_match", "environment_unmet"], out var response, out var error), error);
        return response!;
    }

    [Fact]
    public void ExpectNamesTheUnmetEnvironmentForTheExpectedAllomorphInTheSameRejection()
    {
        var parser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids));
        Assert.Equal("no_morph_match", parser.Candidates[0].Rejection!.Kind);
        var trace = Project(EnvironmentUnmetTrace((17, "right")).Completed());

        var rejection = WhyNotTraceStops.Apply(parser, trace).Candidates[0].Rejection!;

        Assert.Equal("environment_unmet", rejection.Kind);
        Assert.Equal($"Expected sal: on a path for this word, allomorph {Canon(0x111)}: environment {Canon(17)} unmet on the right.", rejection.Plain);
        Assert.Equal("trace_recorded", rejection.Provenance);
        Assert.Equal("right", rejection.Environment!.Side);
        Assert.Equal(G(17), rejection.Environment.FieldWorksGuid);
        Assert.Equal(G(0x111), rejection.Target!.FieldWorksGuid);
        Assert.Equal(1, rejection.Position);
    }

    [Fact]
    public void ExpectTiesAnUnmetEnvironmentOnlyToTheCandidateItNamesMostSpecificallyNotOneSharingJustTheEntry()
    {
        var first = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids)).Candidates[0];
        var sameEntryOtherMsa = first with
        {
            Index = 1,
            Candidate = "sal2",
            Rejection = first.Rejection! with
            {
                Morphs = [new WhyNotMorph("sal2", null, G(0x100), G(0x202), G(0x211))],
                Target = null,
            },
        };
        var both = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids)) with { Candidates = [first, sameEntryOtherMsa] };
        var trace = Project(EnvironmentUnmetTrace((17, "right")).Completed());

        var result = WhyNotTraceStops.Apply(both, trace).Candidates;

        Assert.Equal("environment_unmet", result[0].Rejection!.Kind);
        Assert.Equal("no_morph_match", result[1].Rejection!.Kind);
        Assert.Contains("(not tied to sal2)", result[1].Rejection!.Plain, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectKeepsTheParsersAnswerAndAddsWordStopsWhenNoUnmetEnvironmentIsTied()
    {
        var parser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids));
        var trace = new Trace().Path(0, "intermediate", parent: null)
            .Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "budget", NoOperands())
            .Path(2, "cut", firstReject: 1).Event(1, 2, "cut", "search", "budget", NoOperands())
            .Path(3, "rejected", firstReject: 2).Event(2, 3, "reject", "validity", "validity_rejected", NoOperands());

        var rejection = WhyNotTraceStops.Apply(parser, Project(trace.Completed())).Candidates[0].Rejection!;

        Assert.Equal("no_morph_match", rejection.Kind);
        Assert.EndsWith(" The word's trace also recorded: budget on 2 path(s); validity_rejected on 1 path(s).",
            rejection.Plain, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectLeavesAnAcceptedCandidateAndAnUnrelatedUnmetEnvironmentUntiedToIt()
    {
        var accepted = Expected(WhyNotFixtures.Report(WhyNotFixtures.Accepted));
        var trace = Project(EnvironmentUnmetTrace((17, "left")).Completed());
        Assert.Same(accepted.Candidates[0], WhyNotTraceStops.Apply(accepted, trace).Candidates[0]);

        var other = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatch));
        var rejection = WhyNotTraceStops.Apply(other, trace).Candidates[0].Rejection!;
        Assert.Equal("no_morph_match", rejection.Kind);
        Assert.Contains("(not tied to sal)", rejection.Plain, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectAddsTheStopToAnUnknownAnswersNote()
    {
        var parser = Expected(WhyNotFixtures.Report(WhyNotFixtures.Unknown));
        var trace = new Trace().Path(0, "intermediate", parent: null)
            .Path(1, "cut", firstReject: 0).Event(0, 1, "cut", "search", "cut_unattributed", NoOperands());

        var candidate = WhyNotTraceStops.Apply(parser, Project(trace.Completed())).Candidates[0];

        Assert.Equal("unknown", candidate.Result);
        Assert.Equal("unclassified_failure", candidate.Stop);
        Assert.Contains("cut_unattributed on 1 path(s) (BUG INDICATOR", candidate.StopNote, StringComparison.Ordinal);
    }

    [Fact]
    public void LookupFeaturesProjectsOperandsAndIsSurfacedByWhyNotTraceStops()
    {
        var featureOperands = new JsonObject
        {
            ["features"] = new JsonArray(new JsonObject
            {
                ["path"] = new JsonArray(new JsonObject { ["kind"] = "feature", ["key"] = G(70) }),
                ["values"] = new JsonArray(new JsonObject { ["kind"] = "value", ["key"] = G(71) }),
            }),
        };
        var trace = new Trace()
            .Authored("feature", 70)
            .Authored("value", 71)
            .Allomorph("sal", 0x111, 0x100, 0x201)
            .Path(0, "intermediate", parent: null)
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "lookup", "lookup_features", featureOperands, ("subject", "allomorph", Key("allomorph", "sal")));
        var projected = Project(trace.Completed());
        var ev = projected.Paths.Single().EarliestRejection!;
        Assert.Equal("lookup_features", ev.Reason);
        Assert.Contains(Canon(70) + "=" + Canon(71), ev.Operands["features"], StringComparison.Ordinal);
        Assert.Contains(Canon(70) + "=" + Canon(71), ev.Sentence, StringComparison.Ordinal);

        var parser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids));
        var tied = WhyNotTraceStops.Apply(parser, projected).Candidates[0].Rejection!;
        Assert.Equal("feature_clash", tied.Kind);
        Assert.Equal("trace_recorded", tied.Provenance);
        Assert.Equal(G(0x111), tied.Target!.FieldWorksGuid);
        Assert.Contains(Canon(70) + "=" + Canon(71), tied.Plain, StringComparison.Ordinal);
        Assert.DoesNotContain("(not tied to sal)", tied.Plain, StringComparison.Ordinal);
        Assert.DoesNotContain("also recorded:", tied.Plain, StringComparison.Ordinal);

        var untiedParser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatch));
        var untied = WhyNotTraceStops.Apply(untiedParser, projected).Candidates[0].Rejection!;
        Assert.Equal("no_morph_match", untied.Kind);
        Assert.Contains("(not tied to sal)", untied.Plain, StringComparison.Ordinal);
    }

    private static JsonObject SynFeature(int pathGuid, int valueGuid) => new()
    {
        ["domain"] = "syntactic",
        ["path"] = new JsonArray(new JsonObject { ["kind"] = "feature", ["key"] = G(pathGuid) }),
        ["values"] = new JsonArray(new JsonObject { ["kind"] = "value", ["key"] = G(valueGuid) }),
    };

    private static JsonObject RequiredSynFeature(int pathGuid, int valueGuid, int order, string polarity = "required") => new()
    {
        ["feature"] = SynFeature(pathGuid, valueGuid),
        ["polarity"] = polarity,
        ["order"] = order,
        ["group"] = null,
    };

    [Fact]
    public void LookupFeaturesV0540DiffsBeyondCapAndUpgradesTiedCandidateWithoutDuplicatingInRest()
    {
        var trace = new Trace()
            .Authored("entry", 0x100)
            .Allomorph("sal", 0x111, 0x100, 0x201);
        var required = new JsonArray();
        var actual = new JsonArray();
        // First 9 features match (exceeding SentenceFeatureCap = 8); feature 10 clashes.
        for (var i = 0; i < 9; i++)
        {
            var f = 100 + i * 2;
            var v = 101 + i * 2;
            trace.Authored("feature", f).Authored("value", v);
            required.Add(RequiredSynFeature(f, v, i));
            actual.Add(SynFeature(f, v));
        }
        trace.Authored("feature", 150).Authored("value", 151).Authored("value", 152);
        required.Add(RequiredSynFeature(150, 151, 9));
        actual.Add(SynFeature(150, 152));
        var operands = new JsonObject
        {
            ["kind"] = "features", ["status"] = "captured",
            ["required"] = required, ["actual"] = actual,
        };
        trace.Path(0, "intermediate", parent: null)
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "lookup", "lookup_features", operands,
                ("subject", "entry", G(0x100)),
                ("candidate", "allomorph", Key("allomorph", "sal")));

        var projected = Project(trace.Completed());
        var ev = projected.Paths.Single().EarliestRejection!;
        Assert.Equal("entry", ev.Subject.Kind);
        Assert.Contains($"Entry {Canon(0x100)} (allomorph {Canon(0x111)})", ev.Sentence, StringComparison.Ordinal);
        Assert.Contains($"{Canon(150)} (required {Canon(151)}, had {Canon(152)})", ev.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain(Canon(100), ev.Sentence, StringComparison.Ordinal);
        var clash = Assert.Single(ev.FeatureClashes!);
        Assert.Equal(new WhyNotFeature(Canon(150), Canon(151), Canon(152)), clash);
        Assert.Equal(0, ev.FeatureClashesOmitted);

        var parser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids));
        var upgraded = WhyNotTraceStops.Apply(parser, projected).Candidates[0].Rejection!;
        Assert.Equal("feature_clash", upgraded.Kind);
        Assert.Equal("trace_recorded", upgraded.Provenance);
        Assert.Equal("allomorph", upgraded.Target!.Type);
        Assert.Equal(G(0x111), upgraded.Target.FieldWorksGuid);
        Assert.Equal([clash], upgraded.Features);
        Assert.Equal(0, upgraded.FeaturesOmitted);
        Assert.Contains($"{Canon(150)} (required {Canon(151)}, had {Canon(152)})", upgraded.Plain, StringComparison.Ordinal);
        Assert.DoesNotContain("also recorded:", upgraded.Plain, StringComparison.Ordinal);

        var untiedParser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatch));
        var untied = WhyNotTraceStops.Apply(untiedParser, projected).Candidates[0].Rejection!;
        Assert.Equal("no_morph_match", untied.Kind);
        Assert.Contains("(not tied to sal)", untied.Plain, StringComparison.Ordinal);
        Assert.Contains($"{Canon(150)} (required {Canon(151)}, had {Canon(152)})", untied.Plain, StringComparison.Ordinal);
    }

    [Fact]
    public void LookupFeaturesCapsStructuredClashesAtMaxFeaturesAndFallsBackWhenNoDiff()
    {
        var trace = new Trace().Authored("entry", 0x100).Allomorph("sal", 0x111, 0x100, 0x201);
        var required = new JsonArray();
        var actual = new JsonArray();
        for (var i = 0; i < 10; i++)
        {
            var f = 200 + i * 3;
            var vr = 201 + i * 3;
            var va = 202 + i * 3;
            trace.Authored("feature", f).Authored("value", vr).Authored("value", va);
            required.Add(RequiredSynFeature(f, vr, i));
            actual.Add(SynFeature(f, va));
        }
        trace.Path(0, "intermediate", parent: null)
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "lookup", "lookup_features",
                new JsonObject { ["required"] = required, ["actual"] = actual },
                ("subject", "entry", G(0x100)),
                ("candidate", "allomorph", Key("allomorph", "sal")));

        var projected = Project(trace.Completed());
        var ev = projected.Paths.Single().EarliestRejection!;
        Assert.Equal(WhyNotLimits.MaxFeatures, ev.FeatureClashes!.Count);
        Assert.Equal(2, ev.FeatureClashesOmitted);
        Assert.Contains("and 2 more", ev.Sentence, StringComparison.Ordinal);
        var applied = WhyNotTraceStops.Apply(Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids)), projected);
        var upgraded = applied.Candidates[0].Rejection!;
        Assert.Equal(WhyNotLimits.MaxFeatures, upgraded.Features.Count);
        Assert.Equal(2, upgraded.FeaturesOmitted);
        Assert.True(upgraded.Plain.Length <= WhyNotLimits.MaxSentence);
        Assert.EndsWith("…", upgraded.Plain, StringComparison.Ordinal);
        Assert.Equal(1, applied.Bound.SentencesShortened);

        var matching = new Trace().Authored("entry", 0x100).Authored("feature", 300).Authored("value", 301)
            .Path(0, "intermediate", parent: null).Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "lookup", "lookup_features",
                new JsonObject
                {
                    ["required"] = new JsonArray(RequiredSynFeature(300, 301, 0)),
                    ["actual"] = new JsonArray(SynFeature(300, 301)),
                },
                ("subject", "entry", G(0x100)));
        var fallback = Project(matching.Completed()).Paths.Single().EarliestRejection!;
        Assert.Null(fallback.FeatureClashes);
        Assert.Contains($"(requires [{Canon(300)}={Canon(301)}]; has [{Canon(300)}={Canon(301)}])", fallback.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void LookupFeaturesIgnoresUnconstrainedFeaturesAndReportsOnlyIncompatiblePairs()
    {
        var trace = new Trace()
            .Authored("entry", 0x100)
            .Authored("feature", 500).Authored("value", 501)
            .Authored("feature", 510).Authored("value", 511)
            .Authored("feature", 520).Authored("value", 521).Authored("value", 522)
            .Authored("feature", 530).Authored("value", 531)
            .Path(0, "intermediate", parent: null)
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "lookup", "lookup_features",
                new JsonObject
                {
                    ["required"] = new JsonArray(
                        RequiredSynFeature(500, 501, 0),
                        RequiredSynFeature(520, 521, 1),
                        RequiredSynFeature(530, 531, 2, polarity: "excluded")),
                    ["actual"] = new JsonArray(
                        SynFeature(510, 511),
                        SynFeature(520, 522),
                        SynFeature(530, 531)),
                },
                ("subject", "entry", G(0x100)));

        var ev = Project(trace.Completed()).Paths.Single().EarliestRejection!;

        Assert.Equal(
        [
            new WhyNotFeature(Canon(520), Canon(521), Canon(522)),
            new WhyNotFeature(Canon(530), "not " + Canon(531), Canon(531)),
        ], ev.FeatureClashes!);
        Assert.DoesNotContain(Canon(500), ev.Sentence, StringComparison.Ordinal);
        Assert.DoesNotContain(Canon(510), ev.Sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void LookupFeaturesTiesVariantCandidateThroughRelatedAllomorphMsaAndForm()
    {
        const int mainEntry = 0x501;
        const int varEntry = 0x500;
        const int varForm = 0x511;
        const int mainMsa = 0x601;
        const int otherMsa = 0x602;
        var trace = new Trace()
            .Authored("entry", varEntry)
            .Authored("feature", 400).Authored("value", 401).Authored("value", 402)
            .Allomorph("var", varForm, varEntry, mainMsa)
            .Path(0, "intermediate", parent: null)
            .Path(1, "rejected", firstReject: 0)
            .Event(0, 1, "reject", "lookup", "lookup_features",
                new JsonObject
                {
                    ["required"] = new JsonArray(RequiredSynFeature(400, 401, 0)),
                    ["actual"] = new JsonArray(SynFeature(400, 402)),
                },
                ("subject", "entry", G(varEntry)),
                ("candidate", "allomorph", Key("allomorph", "var")));

        var baseCandidate = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids)).Candidates[0];
        var mainEntryCandidate = baseCandidate with
        {
            Index = 0, Candidate = "mainEntry",
            Rejection = baseCandidate.Rejection! with
            {
                Morphs = [new WhyNotMorph("mainEntry", null, G(mainEntry), G(mainMsa), null)],
                Target = null,
            },
        };
        var variantCandidate = baseCandidate with
        {
            Index = 1, Candidate = "varMain",
            Rejection = baseCandidate.Rejection! with
            {
                Morphs = [new WhyNotMorph("varMain", null, G(varEntry), G(mainMsa), null)],
                Target = null,
            },
        };
        var sameEntrySibling = baseCandidate with
        {
            Index = 2, Candidate = "varOther",
            Rejection = baseCandidate.Rejection! with
            {
                Morphs = [new WhyNotMorph("varOther", null, G(varEntry), G(otherMsa), null)],
                Target = null,
            },
        };
        var response = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids)) with
        {
            Candidates = [mainEntryCandidate, variantCandidate, sameEntrySibling],
        };

        var results = WhyNotTraceStops.Apply(response, Project(trace.Completed())).Candidates;

        Assert.Equal("no_morph_match", results[0].Rejection!.Kind);
        Assert.Contains("(not tied to mainEntry)", results[0].Rejection!.Plain, StringComparison.Ordinal);
        Assert.Equal("feature_clash", results[1].Rejection!.Kind);
        Assert.Equal(G(varForm), results[1].Rejection!.Target!.FieldWorksGuid);
        Assert.Equal([new WhyNotFeature(Canon(400), Canon(401), Canon(402))], results[1].Rejection!.Features);
        Assert.Equal("no_morph_match", results[2].Rejection!.Kind);
        Assert.Contains("(not tied to varOther)", results[2].Rejection!.Plain, StringComparison.Ordinal);
    }

    private sealed class CapturingInvoker(Func<PanGlossRequest, PanGlossOutcome> respond) : IPanGlossInvoker
    {
        public PanGlossRequest? Last { get; private set; }

        public Task<PanGlossOutcome> RunAsync(
            PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            Last = request;
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public void ExpectSaysWhyWhenTheRejectionTraceCouldNotRunAndKeepsTheParsersAnswer()
    {
        var parser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids));
        var invoker = new CapturingInvoker(_ => new PanGlossOutcome.Unavailable("the parser is gone"));

        var shown = WhyNotQuery.NameTraceStops(invoker, "g.fwdata", "p", "w", parser, "baseline", CancellationToken.None);

        Assert.Same(parser.Candidates[0], shown.Candidates[0]);
        var note = Assert.Single(shown.Notes);
        Assert.StartsWith("The rejection trace could not run: ", note, StringComparison.Ordinal);
        Assert.EndsWith("The parser's why-not answer is shown unchanged.", note, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectRunsItsTraceUnderTheWhyNotsOwnWorkLimitAndTimeout()
    {
        var parser = Expected(WhyNotFixtures.Report(WhyNotFixtures.NoMorphMatchWithGuids));
        var invoker = new CapturingInvoker(_ => EnvironmentUnmetTrace((17, "right")).Completed());

        WhyNotQuery.NameTraceStops(invoker, "g.fwdata", "p", "w", parser, "baseline", CancellationToken.None);

        var request = Assert.IsType<PanGlossRequest.RejectionTrace>(invoker.Last);
        Assert.Equal(PanGlossRequest.WhyNot.WorkLimit.ToWorkCapArgument(), request.WorkLimit!.ToWorkCapArgument());
        Assert.Equal(PanGlossRequest.WhyNot.SequenceTimeoutMs, request.WordTimeoutMs);
    }
}

/// <summary>Skips unless the directory of captures the parser's own release probes wrote is named.</summary>
public sealed class PinnedTraceFactAttribute : FactAttribute
{
    public const string Variable = "MOTIF_TRACE_PIN_DIR";

    public PinnedTraceFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)) ||
            !System.IO.Directory.Exists(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to a directory of pangloss.diagnostic captures to replay them.";
    }
}

public sealed class RejectionTracePinReplayTests
{
    private static string Dir => Environment.GetEnvironmentVariable(PinnedTraceFactAttribute.Variable)!;

    private static CommandOutcome<RejectionTraceResponse> Read(string file) =>
        RejectionTraceQuery.Shape(new PanGlossOutcome.Completed(System.IO.File.ReadAllText(System.IO.Path.Combine(Dir, file)),
            string.Empty, TimeSpan.Zero), "p", "w", 16, "baseline");

    [PinnedTraceFact]
    public void EveryParserProbeCaptureProjects()
    {
        foreach (var file in System.IO.Directory.GetFiles(Dir, "*.jsonl"))
        {
            var result = Read(System.IO.Path.GetFileName(file));
            Assert.True(result.Succeeded, file + ": " + result.Refusal?.Message);
            Assert.All(result.Value!.Paths.Where(p => p.EarliestRejection is not null),
                p => Assert.False(string.IsNullOrEmpty(p.EarliestRejection!.Sentence)));
        }
    }

    [PinnedTraceFact]
    public void ATerminalLookupStopOnAStructuralStratumIsAnExplicitUnknown()
    {
        var path = Read("terminal.jsonl").Value!.Paths.Single(p => p.Outcome == "rejected");

        Assert.Equal("lookup_no_seed", path.EarliestRejection!.Reason);
        Assert.False(path.EarliestRejection.Subject.Resolved);
        Assert.StartsWith("unknown:", path.EarliestRejection.Subject.Unknown);
    }

    [PinnedTraceFact]
    public void ATargetProbeNamesItsOutputMorphsByCanonicalId()
    {
        var output = Assert.Single(Read("target.jsonl").Value!.Outputs);

        Assert.Equal("kkt", output.Surface);
        Assert.Equal("AAAAAAAAAAAAAAAAAAAAMA", Assert.Single(output.Morphs).Entry!.Ids.Single().Id);
    }
}
