using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// What <c>generate --batch</c> makes of PanGloss's batch rows: every surface with its ids and rule path, a none row
/// with its cause, an error row kept, and a bounded summary. The rows are recorded from PanGloss v0.35.6 on a synthetic
/// snapshot, so no project or parser runs.
/// </summary>
public sealed class GenerateBatchQueryTests
{
    private const string Entry = "00000000-0000-0000-0000-000000000040";
    private const string Msa = "00000000-0000-0000-0000-000000000042";
    private const string AffixEntry = "00000000-0000-0000-0000-000000000050";
    private const string AffixMsa = "00000000-0000-0000-0000-000000000052";

    private static readonly ResolvedMorpheme Affix = new(AffixEntry, AffixMsa, "MoInflAffMsa", "-s");

    private const string OkRow = $$"""
        {"cause":null,"cellIndex":0,"comboKey":"{{AffixMsa}}","complete":true,"id":"a","line":1,"op":"generate","seeds":[{"allomorphs":[
         {"allomorphId":1,"entryGuid":"{{Entry}}","formGuid":"00000000-0000-0000-0000-000000000041","msaGuid":"{{Msa}}","role":"root","ruleName":null,"shape":"ranna"},
         {"allomorphId":null,"entryGuid":"{{AffixEntry}}","formGuid":null,"msaGuid":"{{AffixMsa}}","role":"rule","ruleName":"-s","shape":null}],
         "seedKey":"r0/p0","surfaces":[{"alternatives":[],"derivations":1,"steps":[{"input":"ranna","output":"ranna+s","rule":{"guid":"{{AffixMsa}}","id":"x","kind":"morph","name":"-s"},"stratum":"Morphology","subrule":0}],
         "stepsUnresolved":false,"surface":"rannas"}],"traceTruncated":false}],"status":"ok","stopReason":null,
         "target":{"entryGuid":"{{Entry}}","msaGuid":"{{Msa}}","senseGuid":"00000000-0000-0000-0000-000000000043"},"type":"result"}
        """;

    private const string NoneRow = $$"""
        {"cause":{"code":"generated_empty","detail":"1 seed choices ran and none produced a surface"},"cellIndex":0,"comboKey":"-","complete":true,"id":"a","line":1,
         "seeds":[{"allomorphs":[],"seedKey":"r0/p0","surfaces":[],"traceTruncated":false}],"status":"none","stopReason":null,
         "target":{"entryGuid":"{{Entry}}","msaGuid":"{{Msa}}"},"type":"result"}
        """;

    private const string CapRow = $$"""
        {"cause":{"code":"cap","detail":"work_limit"},"complete":false,"id":"b","line":2,"seeds":[],"status":"none","stopReason":"work_limit",
         "target":{"entryGuid":"{{Entry}}","msaGuid":"{{Msa}}"},"type":"result"}
        """;

    private const string ErrorRow = """
        {"cause":{"code":"unknown_entry","message":"no compiled source entry 99"},"code":"unknown_entry","id":"c","line":3,"message":"no compiled source entry 99","status":"error","type":"error"}
        """;

    private static GenerateBatchQuery.Planned PlanWithCell() => new(
        [new GenerateBatchQuery.PlannedLine(1, "a", Entry, "00000000-0000-0000-0000-000000000043", null, [[Affix]]), null, null],
        [], false);

    [Fact]
    public void AnOkRowKeepsEverySurfaceWithItsAllomorphIdsRuleStepsAndCell()
    {
        var row = GenerateBatchQuery.Project(OkRow, PlanWithCell());

        Assert.Equal("ok", row.Status);
        Assert.Null(row.Cause);
        Assert.Equal(1, row.Line);
        Assert.Equal(Msa, row.Target.Msa);
        Assert.Equal("00000000-0000-0000-0000-000000000043", row.Target.Sense);
        Assert.Equal(AffixMsa, row.ComboKey);
        Assert.Equal("-s", Assert.Single(row.Cell!).Form);
        var surface = Assert.Single(row.Surfaces);
        Assert.Equal("rannas", surface.Surface);
        Assert.Equal(Entry, surface.Allomorphs[0].EntryGuid);
        Assert.Equal("-s", surface.Steps.Single().Rule.Name);
    }

    [Fact]
    public void ANoneRowSaysWhyAndAnErrorRowIsKept()
    {
        var none = GenerateBatchQuery.Project(NoneRow, PlanWithCell());
        var error = GenerateBatchQuery.Project(ErrorRow, PlanWithCell());

        Assert.Equal("none", none.Status);
        Assert.Equal("generated_empty", none.Cause!.Code);
        Assert.Empty(none.Surfaces);
        Assert.Equal("error", error.Status);
        Assert.Equal("unknown_entry", error.Cause!.Code);
        Assert.Equal(3, error.Line);
    }

    [Fact]
    public void AMalformedParserRowBecomesAnErrorRowNotAGuess()
    {
        var row = GenerateBatchQuery.Project("""{"line":4,"id":"d","status":"ok","type":"result"}""", PlanWithCell());

        Assert.Equal("error", row.Status);
        Assert.Equal("parser_row_unreadable", row.Cause!.Code);
        Assert.Equal(4, row.Line);
    }

    [Fact]
    public void TheSummaryCountsStatusesAndCausesQuotesTheFirstAndSaysWhenItIsIncomplete()
    {
        var plan = PlanWithCell();
        var rows = new[] { OkRow, NoneRow, CapRow, ErrorRow }.Select(json => GenerateBatchQuery.Project(json, plan)).ToArray();

        var summary = GenerateBatchQuery.Summarize("/tmp/out.jsonl", rows, "sha256:ab", "0.35.6", "baseline");

        Assert.Equal(4, summary.Rows);
        Assert.Equal(1, summary.Surfaces);
        Assert.Equal(1, summary.Incomplete);
        Assert.Equal([1, 2, 1], [summary.Status["error"], summary.Status["none"], summary.Status["ok"]]);
        Assert.Equal(1, summary.Causes["generated_empty"]);
        Assert.Equal(2, summary.FirstNone.Count);
        Assert.Equal("unknown_entry", Assert.Single(summary.FirstErrors).Cause.Code);
        Assert.False(summary.Complete);
    }

    [Fact]
    public void ExplainBatchPrintsTodaysSummaryJsonByteForByte()
    {
        var plan = PlanWithCell();
        var rows = new[] { OkRow, NoneRow, CapRow, ErrorRow }.Select(json => GenerateBatchQuery.Project(json, plan)).ToArray();
        var summary = GenerateBatchQuery.Summarize("/tmp/out.jsonl", rows, "sha256:ab", "0.35.6", "baseline");

        var shaped = ExplainOutput.Shape(new ExplainRequest("p.fwdata", Batch: "rows.jsonl", Out: "/tmp/out.jsonl"), summary, TestActors.Person);

        Assert.True(shaped.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(summary),
            SIL.Motif.Contract.Responses.ProjectionJson.Serialize(shaped.Value));
        Assert.NotNull(shaped.Value!["rows"]);
    }

    [Fact]
    public void ABatchSummaryPastTheReplyBudgetIsNeverCutAndNeverGainsTruncated()
    {
        var plan = PlanWithCell();
        var rows = Enumerable.Range(0, 400).Select(index => GenerateBatchQuery.Project(
            ErrorRow.Replace("\"id\":\"", "\"id\":\"" + index + "-" + new string('x', 200), StringComparison.Ordinal), plan)).ToArray();
        var summary = GenerateBatchQuery.Summarize("/tmp/out.jsonl", rows, "sha256:ab", "0.35.6", "baseline");
        var whole = SIL.Motif.Contract.Responses.ProjectionJson.Serialize(summary);

        var shaped = ExplainOutput.Shape(new ExplainRequest("p.fwdata", Batch: "rows.jsonl", Out: "/tmp/out.jsonl"), summary, TestActors.Person);

        Assert.True(shaped.Succeeded);
        Assert.Equal(whole, SIL.Motif.Contract.Responses.ProjectionJson.Serialize(shaped.Value));
        Assert.Null(shaped.Value!["truncated"]);
    }

    [Fact]
    public void ARequestLineNamesTheTargetCellAndAlwaysAsksForTheTrace()
    {
        var line = new GenerateBatchQuery.PlannedLine(1, "a", Entry, "s1", null, [[Affix], []]).ToLine(500, 9);

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        Assert.Equal(Entry, root.GetProperty("target").GetProperty("entryGuid").GetString());
        Assert.Equal("s1", root.GetProperty("target").GetProperty("senseGuid").GetString());
        Assert.Equal(2, root.GetProperty("cell").GetProperty("msas").GetArrayLength());
        Assert.Equal(AffixMsa, root.GetProperty("cell").GetProperty("msas")[0][0].GetProperty("msaGuid").GetString());
        Assert.True(root.GetProperty("trace").GetBoolean());
        Assert.Equal(500, root.GetProperty("wordTimeoutMs").GetInt32());
        Assert.Equal(9, root.GetProperty("maxWork").GetInt32());
    }

    [Fact]
    public void TheParserRequestNamesGenerateRequestsAndOut()
    {
        var info = new System.Diagnostics.ProcessStartInfo();

        new PanGlossRequest.GenerateRequests("g.fwdata", [], "/o/rows.jsonl").AddArguments(info, "/s");

        Assert.Equal(["generate", "g.fwdata", "--requests", Path.Combine("/s", "requests.jsonl"), "--out", "/o/rows.jsonl"], info.ArgumentList);
    }

    [Fact]
    public void TheArtifactHoldsOneJsonRowPerLineInTheOrderAdded()
    {
        var plan = PlanWithCell();
        var rows = new[] { OkRow, ErrorRow }.Select(json => GenerateBatchQuery.Project(json, plan)).ToArray();
        var path = MachineScope.Scratch("motif-generate-batch-" + Guid.NewGuid().ToString("N"), "rows.jsonl");
        try
        {
            using (var writer = new GenerateBatchArtifact.Writer(path))
            {
                foreach (var row in rows) writer.Add(row);
                writer.Commit();
            }

            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            using var first = JsonDocument.Parse(lines[0]);
            Assert.Equal("rannas", first.RootElement.GetProperty("surfaces")[0].GetProperty("surface").GetString());
            Assert.Equal(GenerateBatchSchema.RowId, first.RootElement.GetProperty("schema").GetString());
            using var second = JsonDocument.Parse(lines[1]);
            Assert.Equal("unknown_entry", second.RootElement.GetProperty("cause").GetProperty("code").GetString());
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    private sealed class FakeInvoker(Func<PanGlossRequest.GenerateRequests, PanGlossOutcome> run) : IPanGlossInvoker
    {
        public TimeSpan? Cap { get; private set; }

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            Cap = wallClockCap;
            return Task.FromResult(run((PanGlossRequest.GenerateRequests)request));
        }
    }

    private static PanGlossOutcome Completed() => new PanGlossOutcome.Completed(string.Empty, string.Empty, TimeSpan.Zero);

    private static GenerateBatchQuery.Planned PlanOfLines(int count) => new(
        Enumerable.Range(1, count).Select(n => (GenerateBatchQuery.PlannedLine?)new GenerateBatchQuery.PlannedLine(n, "r" + n, Entry, null, Msa, null)).ToArray(),
        [], false);

    private static GenerateBatchResponse Run(GenerateBatchQuery.Planned plan, FakeInvoker invoker, string outPath, int? timeoutMs = null)
    {
        var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", outPath, null, timeoutMs), TestActors.Person, invoker, "0.35.6", "g.fwdata",
            "sha256:ab", "baseline", plan, CancellationToken.None);
        return Assert.IsType<GenerateBatchResponse>(outcome.Value);
    }

    private static string OutPath() => MachineScope.Scratch("motif-generate-batch-" + Guid.NewGuid().ToString("N"), "out.jsonl");

    private static string NoneAt(int line) =>
        NoneRow.Replace("\"line\":1", "\"line\":" + line).Replace("\"id\":\"a\"", "\"id\":\"r" + line + "\"").Replace("\r", " ").Replace("\n", " ");

    private static readonly ResolvedMorpheme Deriv = new(AffixEntry, "00000000-0000-0000-0000-000000000062", "MoDerivAffMsa", "-uvv");

    private static GenerateBatchQuery.Planned PlanOfTwoMorphemeCell() => new(
        [new GenerateBatchQuery.PlannedLine(1, "r1", Entry, null, Msa, [[Deriv, Affix]])], [], false);

    private static string NoneForCell() =>
        NoneAt(1).Replace("\"comboKey\":\"-\"", $"\"comboKey\":\"{Deriv.MsaGuid}+{AffixMsa}\"");

    [Fact]
    public void ACombinationListedInSurfaceOrderIsRefusedByNameWithTheOrderThatGeneratesAndNeverUsed()
    {
        var path = OutPath();
        try
        {
            var requests = new List<string[]>();
            var invoker = new FakeInvoker(request =>
            {
                requests.Add(request.Lines.ToArray());
                File.WriteAllLines(request.OutPath, request.Lines.Count == 1 && requests.Count == 1 ? [NoneForCell()] : [OkRow.Replace("\r", " ").Replace("\n", " ")]);
                return Completed();
            });

            var summary = Run(PlanOfTwoMorphemeCell(), invoker, path);

            var row = Assert.Single(File.ReadAllLines(path));
            using var document = JsonDocument.Parse(row);
            Assert.Equal("none", document.RootElement.GetProperty("status").GetString());
            Assert.Equal(GenerateBatchQuery.GeneratedEmptyOrderCode, document.RootElement.GetProperty("cause").GetProperty("code").GetString());
            var message = document.RootElement.GetProperty("cause").GetProperty("message").GetString()!;
            Assert.Contains("rannas", message);
            Assert.Contains("\"-s\", \"-uvv\"", message);
            Assert.Empty(document.RootElement.GetProperty("surfaces").EnumerateArray());
            Assert.Equal(1, summary.Causes[GenerateBatchQuery.GeneratedEmptyOrderCode]);
            Assert.Equal(0, summary.Surfaces);
            Assert.Equal(2, requests.Count);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Theory]
    [InlineData(false, "did not finish, so the order was not checked")]
    [InlineData(true, "Parser busy, so the order was not checked")]
    public void AProbeThatDoesNotFinishSaysTheOrderWasNotChecked(bool slotsBusy, string said)
    {
        var path = OutPath();
        try
        {
            var calls = 0;
            var invoker = new FakeInvoker(request =>
            {
                calls++;
                if (calls == 1) File.WriteAllLines(request.OutPath, [NoneForCell()]);
                if (calls == 1) return Completed();
                return slotsBusy ? new PanGlossOutcome.Unavailable("The slots stayed busy.") { SlotsBusy = true }
                    : new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(10), "did not finish.");
            });

            Run(PlanOfTwoMorphemeCell(), invoker, path);

            using var document = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path)));
            Assert.Equal("generated_empty", document.RootElement.GetProperty("cause").GetProperty("code").GetString());
            Assert.Contains(said, document.RootElement.GetProperty("cause").GetProperty("message").GetString());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void NoProbeRunsAfterTheRunStoppedEarly()
    {
        var path = OutPath();
        try
        {
            var calls = 0;
            var invoker = new FakeInvoker(request =>
            {
                calls++;
                File.WriteAllLines(request.OutPath, [NoneForCell()]);
                return new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(10), "did not finish.");
            });

            var summary = Run(PlanOfTwoMorphemeCell(), invoker, path);

            Assert.Equal(1, calls);
            Assert.Equal("timed_out", summary.StopReason);
            using var document = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path)));
            Assert.Contains("not checked", document.RootElement.GetProperty("cause").GetProperty("message").GetString());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ACombinationThatGeneratesNothingEitherWayKeepsPanGlossesCauseAndSendsOneProbe()
    {
        var path = OutPath();
        try
        {
            var calls = 0;
            var invoker = new FakeInvoker(request =>
            {
                calls++;
                File.WriteAllLines(request.OutPath, calls == 1 ? [NoneForCell()] : []);
                return Completed();
            });

            Run(PlanOfTwoMorphemeCell(), invoker, path);

            using var document = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path)));
            Assert.Equal("generated_empty", document.RootElement.GetProperty("cause").GetProperty("code").GetString());
            Assert.Equal(2, calls);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void RowsStreamToTheArtifactWhileTheSummaryKeepsOnlyCountersAndTheFirstFive()
    {
        var path = OutPath();
        try
        {
            var plan = PlanOfLines(40);
            var invoker = new FakeInvoker(request =>
            {
                File.WriteAllLines(request.OutPath, Enumerable.Range(1, 40).Select(NoneAt));
                return Completed();
            });

            var summary = Run(plan, invoker, path);

            Assert.Equal(40, summary.Rows);
            Assert.Equal(40, summary.Status["none"]);
            Assert.Equal(40, File.ReadAllLines(path).Length);
            Assert.Equal([1, 2, 3, 4, 5], summary.FirstNone.Select(row => row.Line));
            Assert.Empty(summary.FirstErrors);
            Assert.Null(summary.StopReason);
            Assert.True(summary.Complete);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ATimeoutKeepsTheRowsAlreadyWrittenAndSaysTheRunStoppedEarly()
    {
        var path = OutPath();
        try
        {
            var plan = PlanOfLines(3);
            var invoker = new FakeInvoker(request =>
            {
                // Two whole rows, then the half row a kill leaves behind.
                File.WriteAllText(request.OutPath, NoneAt(1).Replace("\n", " ") + "\n" + NoneAt(2).Replace("\n", " ") + "\n{\"line\":3,\"sta");
                return new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(10), "pangloss generate did not finish.");
            });

            var summary = Run(plan, invoker, path);

            Assert.Equal("timed_out", summary.StopReason);
            Assert.False(summary.Complete);
            Assert.Equal(path, summary.Out);
            Assert.Equal(2, summary.Status["none"]);
            Assert.Equal("no-result", Assert.Single(summary.FirstErrors).Cause.Code);
            Assert.Equal(3, File.ReadAllLines(path).Length);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ASentLineWithNoParserRowBecomesANoResultErrorAndTheRunIsNotComplete()
    {
        var path = OutPath();
        try
        {
            var plan = PlanOfLines(3);
            var invoker = new FakeInvoker(request =>
            {
                File.WriteAllLines(request.OutPath, [NoneAt(1), NoneAt(3)]);
                return Completed();
            });

            var summary = Run(plan, invoker, path);

            var missing = Assert.Single(summary.FirstErrors);
            Assert.Equal(("no-result", 2, "r2"), (missing.Cause.Code, missing.Line, missing.Id));
            Assert.Equal(1, summary.Status["error"]);
            Assert.False(summary.Complete);
            Assert.Null(summary.StopReason);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ARunThatWroteNothingAndWasStoppedIsStillRefused()
    {
        var path = OutPath();
        var invoker = new FakeInvoker(_ => new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(10), "no rows."));

        var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path), TestActors.Person, invoker, "0.35.6", "g", "h", "baseline",
            PlanOfLines(1), CancellationToken.None);

        Assert.NotNull(outcome.Refusal);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void TheWallClockScalesWithTheRowsSentAndHonoursTheTimeout()
    {
        Assert.Equal(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(10 * 60), GenerateBatchQuery.WallClockFor(60, null));
        Assert.Equal(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(2 * 100), GenerateBatchQuery.WallClockFor(100, 2000));
        Assert.Equal(TimeSpan.FromHours(24), GenerateBatchQuery.WallClockFor(100_000, 240000));
    }

    [Fact]
    public void ABatchIoFailureHasItsOwnRefusalCodeThatTheCatalogRegisters()
    {
        var folder = MachineScope.UniqueScratch("motif-generate-batch-");
        Directory.CreateDirectory(folder);
        try
        {
            var blocker = Path.Combine(folder, "blocker");
            File.WriteAllText(blocker, "a file where a folder is needed");
            var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", Path.Combine(blocker, "rows.jsonl")), TestActors.Person, new FakeInvoker(_ => Completed()), "0.35.6", "g",
                "h", "baseline", PlanOfLines(0), CancellationToken.None);

            Assert.Equal(RefusalCodes.GenerateBatchIo, outcome.Refusal!.Code);
            Assert.True(RefusalCatalog.Specs.ContainsKey(RefusalCodes.GenerateBatchIo));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void AGenerateBatchRunLendsAStampedScratchFolderAndRemovesItOnReturn()
    {
        var tempRoot = MachineScope.UniqueScratch("motif-generate-batch-temp-");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var scope = MachineScope.UseTempRoot(tempRoot);
            var outPath = Path.Combine(tempRoot, "out.jsonl");
            string? lentFolder = null;
            var ownerExistedDuringRun = false;
            var invoker = new FakeInvoker(request =>
            {
                lentFolder = Path.GetDirectoryName(request.OutPath);
                ownerExistedDuringRun = lentFolder is not null && File.Exists(lentFolder + ".owner");
                File.WriteAllLines(request.OutPath, [OkRow.Replace("\r", " ").Replace("\n", " ")]);
                return Completed();
            });

            Run(PlanOfLines(1), invoker, outPath);

            Assert.NotNull(lentFolder);
            Assert.True(ownerExistedDuringRun);
            Assert.StartsWith(tempRoot + Path.DirectorySeparatorChar, lentFolder, StringComparison.Ordinal);
            Assert.False(Directory.Exists(lentFolder));
            Assert.False(File.Exists(lentFolder + ".owner"));
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    private const string AmbiguousAffixRow = $$"""
        {"cause":{"code":"ambiguous_identity","message":"GenerateRequestAmbiguousIdentity: entry {{AffixEntry}} and MSA {{AffixMsa}} resolve to multiple compiled morphemes"},"code":"ambiguous_identity","id":"r1","line":1,"message":"GenerateRequestAmbiguousIdentity: entry {{AffixEntry}} and MSA {{AffixMsa}} resolve to multiple compiled morphemes","status":"error","type":"error"}
        """;

    private static string SingleLine(string json) => json.Replace("\r", " ").Replace("\n", " ");

    private static GenerateBatchQuery.CompiledMorphemeRules RulesMap(params ((string Entry, string Msa) Key, string[] Rules)[] entries) =>
        new(entries.ToDictionary(item => (item.Key.Entry.ToLowerInvariant(), item.Key.Msa.ToLowerInvariant()),
            item => (IReadOnlyList<string>)item.Rules));

    [Fact]
    public void ARequestLineEmitsRuleIdOnlyWhenPresent()
    {
        var plain = new GenerateBatchQuery.PlannedLine(1, "a", Entry, null, Msa, [[Affix]]).ToLine(null, null);
        using (var doc = JsonDocument.Parse(plain))
            Assert.False(doc.RootElement.GetProperty("cell").GetProperty("msas")[0][0].TryGetProperty("ruleId", out _));

        var pinned = new GenerateBatchQuery.PlannedLine(1, "a", Entry, null, Msa, [[Affix with { RuleId = "mr-2" }]]).ToLine(null, null);
        using (var doc = JsonDocument.Parse(pinned))
            Assert.Equal("mr-2", doc.RootElement.GetProperty("cell").GetProperty("msas")[0][0].GetProperty("ruleId").GetString());
    }

    [Fact]
    public void ParseCompiledMorphemeRulesReadsTemplatesAndAffixRulesAndDeduplicatesSenses()
    {
        var json = $$"""
            {
              "type": "result",
              "templates": [
                {
                  "slots": [
                    {
                      "affixes": [
                        { "ruleId": "mr-b", "entryGuid": "{{AffixEntry.ToUpperInvariant()}}", "msaGuid": "{{AffixMsa}}" },
                        { "ruleId": "mr-b", "entryGuid": "{{AffixEntry}}", "msaGuid": "{{AffixMsa}}" },
                        { "ruleId": "mr-a", "entryGuid": "{{AffixEntry}}", "msaGuid": "{{AffixMsa}}" }
                      ]
                    }
                  ]
                }
              ],
              "affixRules": [
                { "ruleId": "mr-c", "entryGuid": "{{AffixEntry}}", "msaGuid": "{{AffixMsa}}" },
                { "ruleId": "mr-d", "entryGuid": "{{Entry}}", "msaGuid": "{{Msa}}" }
              ]
            }
            """;

        var parsed = GenerateBatchQuery.ParseCompiledMorphemeRules(json);

        Assert.Null(parsed.Failure);
        Assert.Equal(["mr-a", "mr-b", "mr-c"], parsed.ByIdentity![(AffixEntry, AffixMsa)]);
        Assert.Equal(["mr-d"], parsed.ByIdentity[(Entry, Msa)]);
    }

    [Fact]
    public void AnAmbiguousAffixRowExpandsAcrossCompiledRulesAndLabelsEachOutputRow()
    {
        var path = OutPath();
        try
        {
            var sent = new List<string[]>();
            var invoker = new FakeInvoker(request =>
            {
                sent.Add(request.Lines.ToArray());
                if (sent.Count == 1)
                {
                    File.WriteAllLines(request.OutPath, [SingleLine(AmbiguousAffixRow)]);
                }
                else
                {
                    var row1 = SingleLine(OkRow).Replace("\"id\":\"a\"", "\"id\":\"r1\"").Replace("\"line\":1", "\"line\":1");
                    var row2 = SingleLine(OkRow).Replace("\"id\":\"a\"", "\"id\":\"r1\"").Replace("\"line\":1", "\"line\":2")
                        .Replace("\"surface\":\"rannas\"", "\"surface\":\"rannat\"");
                    File.WriteAllLines(request.OutPath, [row1, row2]);
                }
                return Completed();
            });
            var plan = new GenerateBatchQuery.Planned(
                [new GenerateBatchQuery.PlannedLine(1, "r1", Entry, null, Msa, [[Affix]])], [], false);

            var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path), TestActors.Person,
                invoker, "0.67.0", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None,
                () => RulesMap(((AffixEntry, AffixMsa), ["mr-1", "mr-2"])));

            var summary = Assert.IsType<GenerateBatchResponse>(outcome.Value);
            Assert.True(summary.Complete);
            Assert.Equal(2, summary.Rows);
            Assert.Equal(2, summary.Status["ok"]);
            Assert.Equal(0, summary.Status["error"]);
            Assert.Equal(2, summary.Surfaces);
            Assert.Equal(2, sent.Count);
            Assert.Equal(2, sent[1].Length);
            using (var r1 = JsonDocument.Parse(sent[1][0]))
                Assert.Equal("mr-1", r1.RootElement.GetProperty("cell").GetProperty("msas")[0][0].GetProperty("ruleId").GetString());
            using (var r2 = JsonDocument.Parse(sent[1][1]))
                Assert.Equal("mr-2", r2.RootElement.GetProperty("cell").GetProperty("msas")[0][0].GetProperty("ruleId").GetString());

            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            using var out1 = JsonDocument.Parse(lines[0]);
            using var out2 = JsonDocument.Parse(lines[1]);
            Assert.Equal(1, out1.RootElement.GetProperty("line").GetInt32());
            Assert.Equal(0, out1.RootElement.GetProperty("cellIndex").GetInt32());
            Assert.Equal($"{AffixMsa}#mr-1", out1.RootElement.GetProperty("comboKey").GetString());
            Assert.Equal("mr-1", out1.RootElement.GetProperty("cell")[0].GetProperty("ruleId").GetString());
            Assert.Equal("rannas", out1.RootElement.GetProperty("surfaces")[0].GetProperty("surface").GetString());
            Assert.Equal(1, out2.RootElement.GetProperty("line").GetInt32());
            Assert.Equal(0, out2.RootElement.GetProperty("cellIndex").GetInt32());
            Assert.Equal($"{AffixMsa}#mr-2", out2.RootElement.GetProperty("comboKey").GetString());
            Assert.Equal("mr-2", out2.RootElement.GetProperty("cell")[0].GetProperty("ruleId").GetString());
            Assert.Equal("rannat", out2.RootElement.GetProperty("surfaces")[0].GetProperty("surface").GetString());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void TwoAmbiguousAffixesInOneCombinationExpandToTheirCartesianProduct()
    {
        var path = OutPath();
        try
        {
            var sent = new List<string[]>();
            var invoker = new FakeInvoker(request =>
            {
                sent.Add(request.Lines.ToArray());
                if (sent.Count == 1)
                    File.WriteAllLines(request.OutPath, [SingleLine(AmbiguousAffixRow)]);
                else
                    File.WriteAllLines(request.OutPath, Enumerable.Range(1, request.Lines.Count)
                        .Select(n => SingleLine(OkRow).Replace("\"id\":\"a\"", "\"id\":\"r1\"").Replace("\"line\":1", $"\"line\":{n}")));
                return Completed();
            });
            var plan = PlanOfTwoMorphemeCell();

            var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path), TestActors.Person,
                invoker, "0.67.0", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None,
                () => RulesMap(((Deriv.EntryGuid, Deriv.MsaGuid), ["d1", "d2"]), ((Affix.EntryGuid, Affix.MsaGuid), ["a1", "a2"])));

            var summary = Assert.IsType<GenerateBatchResponse>(outcome.Value);
            Assert.True(summary.Complete);
            Assert.Equal(4, summary.Rows);
            var keys = File.ReadAllLines(path).Select(line =>
            {
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.GetProperty("comboKey").GetString()!;
            }).ToArray();
            Assert.Equal(
            [
                $"{Deriv.MsaGuid}#d1+{AffixMsa}#a1",
                $"{Deriv.MsaGuid}#d1+{AffixMsa}#a2",
                $"{Deriv.MsaGuid}#d2+{AffixMsa}#a1",
                $"{Deriv.MsaGuid}#d2+{AffixMsa}#a2",
            ], keys);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void AnAmbiguousRowOverTheExpansionCapKeepsTheErrorAndExplainsWhy()
    {
        var path = OutPath();
        try
        {
            var invoker = new FakeInvoker(request =>
            {
                File.WriteAllLines(request.OutPath, [SingleLine(AmbiguousAffixRow)]);
                return Completed();
            });
            var combo = Enumerable.Range(0, 14).Select(_ => Affix).ToArray();
            var plan = new GenerateBatchQuery.Planned(
                [new GenerateBatchQuery.PlannedLine(1, "r1", Entry, null, Msa, [combo])], [], false);

            var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path), TestActors.Person,
                invoker, "0.67.0", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None,
                () => RulesMap(((AffixEntry, AffixMsa), ["mr-1", "mr-2"])));

            var summary = Assert.IsType<GenerateBatchResponse>(outcome.Value);
            Assert.False(summary.Complete);
            Assert.Equal(1, summary.Status["error"]);
            Assert.Equal(1, summary.Causes[GenerateBatchQuery.AmbiguousIdentityCode]);
            using var doc = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path)));
            Assert.Contains("exceed 10000 combinations", doc.RootElement.GetProperty("cause").GetProperty("message").GetString());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void AnAmbiguousRowWhoseCellHasNoMultiRuleMorphemeOrWhoseTemplatesLookupFailsKeepsTheError()
    {
        var path = OutPath();
        try
        {
            var invoker = new FakeInvoker(request =>
            {
                File.WriteAllLines(request.OutPath, [SingleLine(AmbiguousAffixRow)]);
                return Completed();
            });
            var plan = new GenerateBatchQuery.Planned(
                [new GenerateBatchQuery.PlannedLine(1, "r1", Entry, null, Msa, [[Affix]])], [], false);

            var singleRule = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path), TestActors.Person,
                invoker, "0.67.0", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None,
                () => RulesMap(((AffixEntry, AffixMsa), ["only-one"])));
            Assert.Equal(1, singleRule.Value!.Status["error"]);
            using (var doc = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path))))
                Assert.Equal(GenerateBatchQuery.AmbiguousIdentityCode, doc.RootElement.GetProperty("cause").GetProperty("code").GetString());

            var failedLookup = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path, Force: true), TestActors.Person,
                invoker, "0.67.0", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None,
                () => new GenerateBatchQuery.CompiledMorphemeRules(null, "templates unavailable."));
            Assert.Equal(1, failedLookup.Value!.Status["error"]);
            using (var doc = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path))))
                Assert.Contains("templates unavailable.", doc.RootElement.GetProperty("cause").GetProperty("message").GetString());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void AnExpandedRowThatGeneratesEmptyInSurfaceOrderStillRunsTheOrderProbe()
    {
        var path = OutPath();
        try
        {
            var calls = 0;
            var invoker = new FakeInvoker(request =>
            {
                calls++;
                if (calls == 1)
                    File.WriteAllLines(request.OutPath, [SingleLine(AmbiguousAffixRow)]);
                else if (calls == 2)
                    File.WriteAllLines(request.OutPath,
                    [
                        NoneAt(1).Replace("\"comboKey\":\"-\"", $"\"comboKey\":\"{Deriv.MsaGuid}+{AffixMsa}\""),
                        SingleLine(OkRow).Replace("\"id\":\"a\"", "\"id\":\"r1\"").Replace("\"line\":1", "\"line\":2"),
                    ]);
                else
                    File.WriteAllLines(request.OutPath, [SingleLine(OkRow)]);
                return Completed();
            });
            var plan = PlanOfTwoMorphemeCell();

            var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path), TestActors.Person,
                invoker, "0.67.0", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None,
                () => RulesMap(((AffixEntry, AffixMsa), ["mr-1", "mr-2"])));

            var summary = Assert.IsType<GenerateBatchResponse>(outcome.Value);
            Assert.Equal(3, calls);
            Assert.Equal(1, summary.Causes[GenerateBatchQuery.GeneratedEmptyOrderCode]);
            var rows = File.ReadAllLines(path).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            var probed = Assert.Single(rows, row => row.GetProperty("status").GetString() == "none");
            Assert.Equal($"{Deriv.MsaGuid}+{AffixMsa}#mr-1", probed.GetProperty("comboKey").GetString());
            Assert.Equal(1, probed.GetProperty("line").GetInt32());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void AnIncompleteAmbiguousRetryMarksTheRunIncompleteAndWritesNoResultRows()
    {
        var path = OutPath();
        try
        {
            var calls = 0;
            var invoker = new FakeInvoker(request =>
            {
                calls++;
                if (calls == 1)
                {
                    File.WriteAllLines(request.OutPath, [SingleLine(AmbiguousAffixRow)]);
                    return Completed();
                }
                File.WriteAllLines(request.OutPath, [SingleLine(OkRow).Replace("\"id\":\"a\"", "\"id\":\"r1\"")]);
                return new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(10), "stopped during retry.");
            });
            var plan = new GenerateBatchQuery.Planned(
                [new GenerateBatchQuery.PlannedLine(1, "r1", Entry, null, Msa, [[Affix]])], [], false);

            var outcome = GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", path), TestActors.Person,
                invoker, "0.67.0", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None,
                () => RulesMap(((AffixEntry, AffixMsa), ["mr-1", "mr-2"])));

            var summary = Assert.IsType<GenerateBatchResponse>(outcome.Value);
            Assert.False(summary.Complete);
            Assert.Equal("timed_out", summary.StopReason);
            Assert.Equal(1, summary.Status["ok"]);
            Assert.Equal(1, summary.Status["error"]);
            Assert.Equal(1, summary.Causes["no-result"]);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void PanGlossSurfaceReadsServeTemplatesCapabilityOnlyWhenAffixRulesAreDeclared()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(SIL.Motif.Tests.PanGloss.WhyNotRecordedTests.Recorded("describe"))!;
        var ops = (System.Text.Json.Nodes.JsonObject)node["interfaces"]!["serveOps"]!;

        ops.Remove("templates");
        Assert.NotNull(PanGlossSurface.ReadDescription(node.ToJsonString(), out _)!.ServeTemplatesRefusal());

        ops["templates"] = System.Text.Json.Nodes.JsonNode.Parse("""{"version":1,"derivationAnswer":["strata"]}""");
        Assert.NotNull(PanGlossSurface.ReadDescription(node.ToJsonString(), out _)!.ServeTemplatesRefusal());

        ops["templates"] = System.Text.Json.Nodes.JsonNode.Parse("""{"version":1,"derivationAnswer":["strata","affixRules","compoundRules"]}""");
        Assert.Null(PanGlossSurface.ReadDescription(node.ToJsonString(), out _)!.ServeTemplatesRefusal());
    }
}
