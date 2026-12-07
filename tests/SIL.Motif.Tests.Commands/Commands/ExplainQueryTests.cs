using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ExplainClassificationTests
{
    private static ExplainRequest Req(string? word = null, string? morpheme = null) => new("p.fwdata", word, morpheme);

    public static TheoryData<ExplainRequest, ExplainKind> Questions => new()
    {
        { Req("w"), ExplainKind.Paths },
        { Req("w") with { Show = "paths", MaxPaths = 4 }, ExplainKind.Paths },
        { Req("w") with { Show = "steps" }, ExplainKind.Steps },
        { Req("w") with { Show = "forms", MaxWork = 5 }, ExplainKind.WordForms },
        { Req("w") with { Show = "work", At = "P" }, ExplainKind.Work },
        { Req("w") with { Expect = ["a,b"] }, ExplainKind.WhyNot },
        { Req("w") with { At = "P", Vs = "baseline" }, ExplainKind.WhyLost },
        { Req(morpheme: "root") with { With = ["-s"] }, ExplainKind.Morpheme },
        { new ExplainRequest("p.fwdata", Batch: "rows.jsonl", Out: "o.jsonl"), ExplainKind.Batch },
        { new ExplainRequest(null, Load: "t.json"), ExplainKind.Load },
    };

    [Theory]
    [MemberData(nameof(Questions))]
    public void EachFlagCombinationOfTheOldVerbsIsOneQuestion(ExplainRequest request, ExplainKind expected)
    {
        var (kind, refusal) = ExplainQuery.Classify(request);
        Assert.Null(refusal);
        Assert.Equal(expected, kind);
    }

    public static TheoryData<ExplainRequest> Wrong => new()
    {
        { Req() },
        { Req("w", "m") },
        { Req("w") with { With = ["-s"] } },
        { Req(morpheme: "m") with { Show = "steps" } },
        { Req("w") with { Show = "bogus" } },
        { Req("w") with { Vs = "other", At = "P" } },
        { Req("w") with { Vs = "baseline" } },
        { Req("w") with { Show = "steps", MaxPaths = 3 } },
        { Req("w") with { Show = "work", MaxPaths = 3 } },
        { Req("w") with { Show = "work", MaxWork = 3 } },
        { Req("w") with { MaxPaths = 65 } },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public void ARequestThatIsNoQuestionIsRefusedWithAWorkedCall(ExplainRequest request)
    {
        var (kind, refusal) = ExplainQuery.Classify(request);
        Assert.Null(kind);
        Assert.Equal("explain.request-invalid", refusal!.Code);
        Assert.True(refusal.Facts!.ContainsKey("next"));
    }

    [Fact]
    public void AWordAskedWithoutMaxPathsIsTheParseWithNoPathTrace()
    {
        var traced = new RejectionTraceResponse("parse", "w", "baseline",
            new RejectionTraceProducer("1", "b", "f", "m", null, null),
            new RejectionTraceSearch("complete", "complete", 1, 2, []),
            new RejectionTraceCapture("full", [], new(0, "exact"), new(0, "exact"), new(0, "exact")), [],
            [new RejectionTracePath(0, null, 0, "accepted", "accepted", 0, null, null, "s")],
            new RejectionTraceBound(16, 1, 1, 0, 0, 0));
        var plain = ExplainQuery.WithoutPaths(traced);
        Assert.Empty(plain.Paths);
        Assert.Equal(traced.Search, plain.Search);
        Assert.Equal(1, plain.Bound.TerminalPathsRetained);
    }
}

public sealed class ExplainOutputTests
{
    private static JsonObject Big(int rows) => new()
    {
        ["word"] = "w",
        ["search"] = new JsonObject { ["status"] = "complete", ["outputCount"] = 1, ["workLimitUsedPercent"] = 3 },
        ["paths"] = new JsonArray(Enumerable.Range(0, rows)
            .Select(i => (JsonNode)new JsonObject { ["id"] = i, ["why"] = new string('x', 120) }).ToArray()),
    };

    [Fact]
    public void AnAnswerThatFitsIsReturnedUntouchedAndByteForByteLikeTheResponse()
    {
        var response = new WhyNotResponse("w", "baseline", "pangloss.whynot", ["no_morph_match"], [], null, new WhyNotBound(0, 0, 0));
        var request = new ExplainRequest("p.fwdata", Word: "w", Expect: ["a"]);
        var shaped = ExplainOutput.Shape(request, response);
        Assert.True(shaped.Succeeded);
        Assert.Equal(ProjectionJson.Serialize(response), ProjectionJson.Serialize(shaped.Value));
    }

    [Fact]
    public void ARejectionTraceKeepsTodaysParseJsonKeys()
    {
        var traced = new RejectionTraceResponse("parse", "w", "baseline",
            new RejectionTraceProducer("1", "b", "f", "m", null, null),
            new RejectionTraceSearch("complete", "complete", 1, 2, []) { WorkCap = new RejectionTraceWorkCap("bounded", 10) },
            new RejectionTraceCapture("full", [], new(0, "exact"), new(0, "exact"), new(0, "exact")), [], [], new RejectionTraceBound(1, 0, 0, 0, 0, 0));
        var shaped = ExplainOutput.Shape(new ExplainRequest("p.fwdata", Word: "w", MaxPaths: 1), traced);
        Assert.Equal(ProjectionJson.Serialize(traced), ProjectionJson.Serialize(shaped.Value));
        var json = shaped.Value!;
        Assert.NotNull(json["search"]!["status"]);
        Assert.NotNull(json["search"]!["outputCount"]);
        Assert.NotNull(json["outputs"]);
    }

    [Fact]
    public void AnOversizeAnswerStopsUnder8KbKeepsCountsAndPagesWithItsCursor()
    {
        var request = new ExplainRequest("p.fwdata", Word: "w");
        var seen = 0;
        string? cursor = null;
        for (var page = 0; page < 40; page++)
        {
            var (document, refusal) = ExplainOutput.Fit(Big(200), ExplainOutput.KeyOf(request), cursor);
            Assert.Null(refusal);
            Assert.True(document!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Length <= ExplainOutput.BudgetBytes);
            Assert.Equal(3, document["search"]!["workLimitUsedPercent"]!.GetValue<int>());
            var rows = document["paths"]!.AsArray().Count;
            Assert.True(rows > 0);
            seen += rows;
            Assert.Equal(200, document["truncated"]!["rows"]!["paths"]!["total"]!.GetValue<int>());
            cursor = document["truncated"]!["nextCursor"]?.GetValue<string>();
            if (cursor is null) break;
        }
        Assert.Equal(200, seen);
        Assert.Null(cursor);
    }

    [Fact]
    public void ACutOutputsListIsNamedWithItsShownCountAndSaysEachOutputKeepsItsMorphs()
    {
        var document = new JsonObject
        {
            ["word"] = "w",
            ["outputs"] = new JsonArray(Enumerable.Range(0, 30).Select(i => (JsonNode)new JsonObject
            {
                ["outputId"] = i,
                ["morphs"] = new JsonArray(Enumerable.Range(0, 5).Select(m => (JsonNode)new JsonObject { ["entry"] = new string('e', 60), ["msa"] = m }).ToArray()),
            }).ToArray()),
        };
        var (fitted, refusal) = ExplainOutput.Fit(document, "key", null);
        Assert.Null(refusal);
        var shown = fitted!["outputs"]!.AsArray().Count;
        Assert.InRange(shown, 1, 29);
        Assert.All(fitted["outputs"]!.AsArray(), output => Assert.Equal(5, output!["morphs"]!.AsArray().Count));
        var note = fitted["truncated"]!["note"]!.GetValue<string>();
        Assert.Contains($"outputs {shown} of 30 (each output with its morphs)", note, StringComparison.Ordinal);
    }

    [Fact]
    public void ALimitShowsAtMostThatManyRowsPerPageAndTheCursorReadsOn()
    {
        var seen = 0;
        string? cursor = null;
        for (var page = 0; page < 20; page++)
        {
            var (document, refusal) = ExplainOutput.Fit(Big(25), "key", cursor, limit: 10);
            Assert.Null(refusal);
            var rows = document!["paths"]!.AsArray().Count;
            Assert.InRange(rows, 1, 10);
            seen += rows;
            cursor = document["truncated"]!["nextCursor"]?.GetValue<string>();
            if (cursor is null) break;
        }
        Assert.Equal(25, seen);
    }

    [Fact]
    public void ACursorFromAnotherQuestionIsPagingInvalid()
    {
        var (first, _) = ExplainOutput.Fit(Big(200), "key-a", null);
        var cursor = first!["truncated"]!["nextCursor"]!.GetValue<string>();
        var (_, refusal) = ExplainOutput.Fit(Big(200), "key-b", cursor);
        Assert.Equal("paging.invalid", refusal!.Code);
        Assert.Equal("paging.invalid", ExplainOutput.Fit(Big(5), "key-a", "not-a-cursor").Refusal!.Code);
    }

    [Fact]
    public void OutWritesTheWholeAnswerWithAReceiptAndRefusesToOverwriteWithoutForce()
    {
        var path = Path.Combine(Path.GetTempPath(), "explain-out-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (receipt, refusal) = ExplainOutput.WriteFull(Big(200), path, false);
            Assert.Null(refusal);
            Assert.Equal((int)new FileInfo(path).Length, receipt!["bytes"]!.GetValue<int>());
            Assert.Equal(200, JsonNode.Parse(File.ReadAllText(path))!["paths"]!.AsArray().Count);
            Assert.Equal("explain.request-invalid", ExplainOutput.WriteFull(Big(1), path, false).Refusal!.Code);
            Assert.Null(ExplainOutput.WriteFull(Big(1), path, true).Refusal);
        }
        finally { File.Delete(path); }
    }
}

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ExplainQueueTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly WalkthroughProject _project = new(pristine);

    public void Dispose() => _project.Dispose();

    [Fact]
    public void ABusyProjectWaitsItsTurnThenRefusesNonZeroWithTheCallToRepeat()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        var patience = ProjectParseLease.QueuePatience;
        ProjectParseLease.QueuePatience = TimeSpan.FromMilliseconds(300);
        try
        {
            var outcome = ExplainQuery.Run(new ExplainRequest(_project.FwDataPath, Word: SeededProject.FirstForm), parser);

            Assert.False(outcome.Succeeded);
            Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.ParseAlreadyRunning, outcome.Refusal!.Code);
            Assert.Equal(SIL.Motif.Contract.Responses.FailureReason.Busy, outcome.Refusal.Reason);
            Assert.Contains("Run the same explain call again", outcome.Refusal.Facts["next"]);
            Assert.Contains("Next: Run the same explain call again", outcome.Refusal.Message);
            Assert.DoesNotContain("parse", FakeParser.Invocations(parser));
        }
        finally { ProjectParseLease.QueuePatience = patience; }
    }

    [Fact]
    public void ACancelledCallStopsWaitingForItsTurnAtOnce()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var cancel = new CancellationTokenSource();
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var outcome = ExplainQuery.Run(new ExplainRequest(_project.FwDataPath, Word: SeededProject.FirstForm), parser, cancel.Token);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the wait ignored the cancellation");
        Assert.False(outcome.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.WordTraceCancelled, outcome.Refusal!.Code);
        Assert.DoesNotContain("parse", FakeParser.Invocations(parser));
    }
}

public sealed class ExplainOutFileEncodingTests
{
    [Fact]
    public void TheFullDocumentIsWrittenWithTextAsWrittenNeverAsUnicodeEscapes()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (receipt, refusal) = ExplainOutput.WriteFull(new JsonObject { ["word"] = "தமிழ்" }, path, force: false);
            Assert.Null(refusal);
            Assert.NotNull(receipt);
            var text = File.ReadAllText(path, System.Text.Encoding.UTF8);
            Assert.Contains("தமிழ்", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\\u", text, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
