using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>The hypothesis ledger (ADR 0046 D11): rules about what may be recorded, and the cost of every lookup.</summary>
public sealed class HypothesisCommandsTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-hypothesis", Guid.NewGuid().ToString("N"));
    private string? _project;

    // The ledger needs only a project file to key its store; no FieldWorks project is opened.
    private string Project
    {
        get
        {
            if (_project is not null) return _project;
            Directory.CreateDirectory(_root);
            _project = Path.Combine(_root, "ledger.fwdata");
            File.WriteAllText(_project, "placeholder");
            return _project;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static HypothesisDraft Draft(string change = "d>r", string mechanism = "environment", string? environment = "_ an",
        int predictions = 25, string neighbour = "none-found") =>
        new("Stem-final d becomes r before -an.", mechanism, change, neighbour, Environment: environment,
            Predictions: Enumerable.Range(0, predictions).Select(i => $"form{i}").ToList(),
            Questions: [new HypothesisQuestionDraft("Is kadan a word?", "yes")]);

    private HypothesisItem Add(HypothesisDraft draft)
    {
        var outcome = HypothesisCommands.Add(new AddHypothesisRequest(Project, "1.0", draft));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Hypothesis;
    }

    private CommandOutcome<HypothesisResponse> Test(string id, string verdict, int predicted = 25, int hits = 60,
        int? losses = 0) => HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(Project, "1.0", id,
        new HypothesisTestResult(verdict, predicted, hits, new Dictionary<string, int> { ["l"] = 20, ["n"] = 30 },
            TrialAttestedLosses: losses)), TestActors.Person);

    private CommandOutcome<HypothesisResponse> Decide(string id, string status, string? by = null, string[]? supersedes = null) =>
        HypothesisCommands.Decide(new DecideHypothesisRequest(Project, "1.0", id, status, "Decided in words.", by, supersedes));

    private void LinkGdr(string id) => Assert.True(HypothesisCommands.Link(new LinkHypothesisRequest(
        Project, "1.0", id, GuideId: "gdr-8", GuideSection: "Examples")).Succeeded);

    [Fact]
    public void NeighboursPageWithinTheReadBudgetAndTheDecisionRecordGoesToAFileWhenItIsOverTheBudget()
    {
        var empty = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r"), TestActors.Person);
        Assert.True(empty.Succeeded, empty.Refusal?.Message);
        var ids = Enumerable.Range(0, 60).Select(i => Add(Draft(environment: "_ a" + i)).HypothesisId).ToList();

        var page = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r"), TestActors.Person).Value!;
        output.WriteLine($"neighbours: {page.Neighbours.Count} of {page.Total} fit {System.Text.Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(page))} bytes");
        Assert.True(page.Neighbours.Count < 60);
        Assert.Equal(60, page.Total);
        Assert.NotNull(page.NextCursor);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(page)) <= ReadBudget.Bytes);
        var seen = page.Neighbours.Count;
        for (var cursor = page.NextCursor; cursor is not null;)
        {
            var next = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r", Cursor: cursor), TestActors.Person).Value!;
            seen += next.Neighbours.Count;
            cursor = next.NextCursor;
        }
        Assert.Equal(60, seen);
        Assert.Equal(2, HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r", Limit: 2), TestActors.Person).Value!.Neighbours.Count);
        var file = Path.Combine(_root, "neighbours.json");
        Assert.Equal(60, HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r", Out: file), TestActors.Person).Value!.Out!.Rows);
        Assert.Equal("paging.invalid", HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r", Cursor: "x"), TestActors.Person).Refusal!.Code);

        foreach (var id in ids)
        {
            Assert.True(Test(id, "FAIL", hits: 1).Succeeded);
            Assert.True(Decide(id, "failed").Succeeded);
        }
        var refused = HypothesisCommands.Report(new HypothesisReportRequest(Project, "1.0", "decisions"), TestActors.Person);
        Assert.Equal("hypothesis.report-over-budget", refused.Refusal!.Code);
        Assert.Equal("60", refused.Refusal.Facts!["rows"]);
        Assert.Contains("--out", refused.Refusal.Message, StringComparison.Ordinal);
        var report = Path.Combine(_root, "decisions.md");
        var written = HypothesisCommands.Report(new HypothesisReportRequest(Project, "1.0", "decisions", report), TestActors.Person).Value!;
        Assert.Equal((60, ""), (written.Count, written.Text));
        Assert.StartsWith("# Hypothesis decisions", File.ReadAllText(report), StringComparison.Ordinal);
        Assert.False(HypothesisCommands.Report(new HypothesisReportRequest(Project, "1.0", "decisions", report), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AControlQueryResultFileIsAcceptedByHypothesisTestOnlyOnceTheTrialLossesAreRecorded()
    {
        var stems = Enumerable.Range(0, 25).Select(i =>
            new SIL.Motif.Contract.Query.QueryRow("m" + i, [[$"s{i:000}ad"], ["e" + i], ["V"], [], ["go"], ["1"], ["0"]])).ToList();
        var held = stems.Select(row => row.Values[0][0][..^1] + "ran").ToList();
        var change = new SIL.Motif.Contract.Query.QueryHypothesis("d", "r", "final", ["an"], ["w"], ["disc"], ["held"], 2, ["l", "n"]);
        var scored = SIL.Motif.Contract.Query.FormQuery.RunHypothesis(new SIL.Motif.Contract.Query.QueryRecord(
            SIL.Motif.Contract.Query.QuerySources.Stems, [], [], Change: change, Score: ["control"], Unit: "stem"), stems, [],
            new SIL.Motif.Contract.Query.QueryHypothesisInputs([], ["x"], held, [], null)).Scores![0];
        var emitted = new HypothesisTestResult(scored.Verdict!, (int)scored.Counts["predicted"], (int)scored.Counts["rule_hits"],
            scored.Controls!.ToDictionary(pair => pair.Key, pair => (int)pair.Value), (int)scored.Counts["margin"]);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
        };
        var json = System.Text.Json.JsonSerializer.Serialize(emitted, options);
        JsonAssert.HasMember(json, "rule_hits", 25);
        var read = System.Text.Json.JsonSerializer.Deserialize<HypothesisTestResult>(json, options)!;
        Assert.Equal("PASS", read.Verdict);
        var id = Add(Draft()).HypothesisId;
        var refused = HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(Project, "1.0", id, read), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Contains("trial_attested_losses", refused.Refusal!.Message);
        Assert.True(HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(Project, "1.0", id, read with { TrialAttestedLosses = 0 }), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ATestDocumentTakesQueryOrSavedAndRefusesBothAndAnUnknownSavedId()
    {
        var id = Add(Draft()).HypothesisId;
        var query = System.Text.Json.Nodes.JsonNode.Parse("{\"version\":\"motif.query.v2\",\"from\":\"stems\"}")!.AsObject();
        var both = HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(Project, "1.0", id, new HypothesisTestResult(Query: query, Saved: "P-msa-no-category")), TestActors.Person);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.QueryDocumentInvalid, both.Refusal!.Code);
        var unknown = HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(Project, "1.0", id, new HypothesisTestResult(Saved: "P-nope")), TestActors.Person);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.GuideQueryRunInvalid, unknown.Refusal!.Code);
    }

    [Fact]
    public void AHypothesisGetsAPermanentIdAndTheNeighboursAlreadyOnItsShape()
    {
        var first = Add(Draft());
        var second = HypothesisCommands.Add(new AddHypothesisRequest(Project, "1.0", Draft(change: "D>R", neighbour: "H-1: same shape, spelled differently")));

        Assert.Equal("H-1", first.HypothesisId);
        Assert.Equal("H-2", second.Value!.Hypothesis.HypothesisId);
        Assert.Equal(["H-1"], second.Value.Neighbours.Select(n => n.HypothesisId));
        Assert.Equal("proposed", first.Status);
    }

    [Fact]
    public void ANeighbourQueryNeedsTheChangeAndNarrowsByEnvironment()
    {
        Add(Draft(environment: "_ an"));
        Add(Draft(environment: "_ un"));

        var any = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r"), TestActors.Person).Value!;
        var narrow = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r", "_ UN"), TestActors.Person).Value!;
        var none = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "n>ng"), TestActors.Person).Value!;
        var refused = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0"), TestActors.Person);

        Assert.Equal(2, any.Neighbours.Count);
        Assert.Equal(["H-2"], narrow.Neighbours.Select(n => n.HypothesisId));
        Assert.Empty(none.Neighbours);
        Assert.Equal(RefusalCodes.HypothesisInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public void AHypothesisWithoutARecordedNeighbourCheckIsRefused()
    {
        var outcome = HypothesisCommands.Add(new AddHypothesisRequest(Project, "1.0", Draft() with { Neighbour = " " }));

        Assert.Equal(RefusalCodes.HypothesisInvalid, outcome.Refusal!.Code);
        Assert.Contains("neighbour", outcome.Refusal.Message);
    }

    [Fact]
    public void ANeighbourIsNoneFoundOrTheIdsOfExistingHypothesesAndNoneFoundIsCheckedAgainstTheLedger()
    {
        Add(Draft());
        var freeText = Draft(change: "x>y") with { Neighbour = "none: queried x>y, no row" };
        Assert.Equal(RefusalCodes.HypothesisRule,
            HypothesisCommands.Add(new AddHypothesisRequest(Project, "1.0", freeText)).Refusal!.Code);
        var unknownId = Draft(change: "x>y", neighbour: "H-77");
        Assert.Equal(RefusalCodes.HypothesisRule,
            HypothesisCommands.Add(new AddHypothesisRequest(Project, "1.0", unknownId)).Refusal!.Code);
        // none-found on a shape the ledger already holds is a false check.
        var liar = HypothesisCommands.Add(new AddHypothesisRequest(Project, "1.0", Draft()));
        Assert.Equal(RefusalCodes.HypothesisRule, liar.Refusal!.Code);
        Assert.Contains("H-1", liar.Refusal.Message);
        Add(Draft(change: "x>y"));
    }

    [Fact]
    public void ASupersessionNamingTheHypothesisItselfIsRefused()
    {
        var id = Add(Draft()).HypothesisId;
        Test(id, "PASS");
        LinkGdr(id);
        var outcome = Decide(id, "passed", supersedes: [id.ToLowerInvariant()]);
        Assert.Equal(RefusalCodes.HypothesisRule, outcome.Refusal!.Code);
        Assert.Contains("itself", outcome.Refusal.Message);
    }

    [Fact]
    public void TheContradictionGuardComparesTheWholeShapeAndABlankPartMatchesOnlyABlank()
    {
        var narrow = Add(Draft(change: "hC>Ch", mechanism: "ordered rule", environment: "_ an")).HypothesisId;
        Test(narrow, "PASS");
        LinkGdr(narrow);
        Assert.True(Decide(narrow, "passed").Succeeded);

        var broad = Add(Draft(change: "hC>Ch", mechanism: "other mechanism", environment: null, neighbour: narrow)).HypothesisId;
        Test(broad, "PASS");
        LinkGdr(broad);
        var outcome = Decide(broad, "passed");
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    [Fact]
    public void APassNeedsTrialLossesRecordedAndTheSkillThresholdsRecomputed()
    {
        var id = Add(Draft()).HypothesisId;
        Assert.Equal(RefusalCodes.HypothesisRule, Test(id, "PASS", losses: null).Refusal!.Code);
        // Best control is 30: 39 hits is under twice that; 19 hits is under the 20-hit floor.
        Assert.Equal(RefusalCodes.HypothesisRule, Test(id, "PASS", hits: 39).Refusal!.Code);
        Assert.Equal(RefusalCodes.HypothesisRule, Test(id, "PASS", hits: 19).Refusal!.Code);
        var noControls = HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(Project, "1.0", id,
            new HypothesisTestResult("PASS", 25, 60, new Dictionary<string, int>(), TrialAttestedLosses: 0)), TestActors.Person);
        Assert.Equal(RefusalCodes.HypothesisRule, noControls.Refusal!.Code);
        Assert.True(Test(id, "PASS", hits: 60).Succeeded);
    }

    [Fact]
    public void APassNeedsTwentyPredictedFormsAndNoAttestedLoss()
    {
        var id = Add(Draft()).HypothesisId;

        Assert.Equal(RefusalCodes.HypothesisRule, Test(id, "PASS", predicted: 19).Refusal!.Code);
        Assert.Equal(RefusalCodes.HypothesisRule, Test(id, "PASS", losses: 1).Refusal!.Code);
        Assert.True(Test(id, "UNDECIDED", predicted: 19).Succeeded);
        var passed = Test(id, "pass");
        Assert.True(passed.Succeeded, passed.Refusal?.Message);
        Assert.Equal(30, passed.Value!.Hypothesis.Tests[^1].Margin);
    }

    [Fact]
    public void AHypothesisPassesOnlyAfterAPassingTestAndAGdrLink()
    {
        var id = Add(Draft()).HypothesisId;
        Assert.Contains("Record the test first", Decide(id, "passed").Refusal!.Message);

        Test(id, "PASS");
        Assert.Contains("--guide <section-id>", Decide(id, "passed").Refusal!.Message);

        LinkGdr(id);
        var decided = Decide(id, "passed");
        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal("GDR-8", decided.Value!.Hypothesis.GuideId);
        Assert.Contains("superseded", Decide(id, "failed").Refusal!.Message);
    }

    [Fact]
    public void ANoGdrReasonStandsInForTheLink()
    {
        var id = Add(Draft()).HypothesisId;
        Test(id, "PASS");
        Assert.True(HypothesisCommands.Link(new LinkHypothesisRequest(Project, "1.0", id, GuideNone: "lexical tag only")).Succeeded);

        Assert.True(Decide(id, "passed").Succeeded);
        Assert.Equal(RefusalCodes.HypothesisInvalid, HypothesisCommands.Link(new LinkHypothesisRequest(
            Project, "1.0", id, GuideId: "GDR-1", GuideSection: "A", GuideNone: "both")).Refusal!.Code);
    }

    // An earlier ruling (build the ordered rule, not a variant) binds a later variant until superseded.
    [Fact]
    public void APassedRuleBindsAnotherMechanismOnTheSameShapeUntilSuperseded()
    {
        var ordered = Add(Draft(change: "hC>Ch", mechanism: "ordered rule", environment: null)).HypothesisId;
        Test(ordered, "PASS");
        LinkGdr(ordered);
        Assert.True(Decide(ordered, "passed").Succeeded);

        var variant = Add(Draft(change: "hC>Ch", mechanism: "bound variant", environment: null,
            neighbour: ordered)).HypothesisId;
        Test(variant, "PASS");
        LinkGdr(variant);

        var refused = Decide(variant, "passed");
        Assert.Equal(RefusalCodes.HypothesisRule, refused.Refusal!.Code);
        Assert.Contains(ordered, refused.Refusal.Message);

        var replaced = Decide(variant, "passed", supersedes: [ordered]);
        Assert.True(replaced.Succeeded, replaced.Refusal?.Message);
        var old = HypothesisCommands.List(new ListHypothesesRequest(Project, "1.0", HypothesisId: ordered)).Value!.Hypotheses[0];
        Assert.Equal("superseded", old.Status);
        Assert.Equal(variant, old.SupersededBy);
    }

    [Fact]
    public void AFailedAttemptIsOnRecordForTheShapeAndASupersededOneNamesItsReplacement()
    {
        var first = Add(Draft()).HypothesisId;
        Test(first, "FAIL", hits: 10);
        Assert.True(Decide(first, "failed").Succeeded);
        var second = Add(Draft(mechanism: "feature", neighbour: first)).HypothesisId;

        var check = HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "d>r"), TestActors.Person).Value!;
        Assert.True(check.HasFailedAttempt);
        Assert.False(check.HasPassed);
        Assert.Equal(RefusalCodes.HypothesisRule, Decide(first, "superseded").Refusal!.Code);
        Assert.Equal(RefusalCodes.HypothesisRule, Decide(first, "superseded", by: first).Refusal!.Code);
        Assert.True(Decide(first, "superseded", by: second).Succeeded);
    }

    [Fact]
    public void ProposalsAndAGdrLinkToAHypothesisAndBackWithoutScanning()
    {
        var id = Add(Draft()).HypothesisId;
        var linked = HypothesisCommands.Link(new LinkHypothesisRequest(Project, "1.0", id, ["proposal/a", "proposal/b"],
            "GDR-8", "Examples")).Value!.Hypothesis;
        HypothesisCommands.Link(new LinkHypothesisRequest(Project, "1.0", id, ["proposal/a"]));

        Assert.Equal(["proposal/a", "proposal/b"], linked.Proposals);
        Assert.Equal("Examples", linked.GuideSection);
        using var database = ProjectMotifDatabase.Open(Project);
        Assert.Equal([id], new HypothesisRepository(database).HypothesesOf("proposal/b"));
    }

    [Fact]
    public void TheFourNumbersAreGradedInStepsAndObjectsPerTypeAreDerived()
    {
        var id = Add(Draft()).HypothesisId;
        HypothesisCommands.Grade(new GradeHypothesisRequest(Project, "1.0", id, "match", "Wolff", 6, ObjectsBefore: 395, TypesBefore: 400));
        var graded = HypothesisCommands.Grade(new GradeHypothesisRequest(Project, "1.0", id, ObjectsAfter: 10, TypesAfter: 400,
            AgentHours: 3, AlternativeHours: 20)).Value!.Hypothesis.Grade;

        Assert.Equal("match", graded.SealedVerdict);
        Assert.Equal(6, graded.WordQuestionsAsked);
        Assert.Equal(0.988, graded.ObjectsPerTypeBefore);
        Assert.Equal(0.025, graded.ObjectsPerTypeAfter);
        Assert.Equal(20, graded.AlternativeHours);
        Assert.Equal(RefusalCodes.HypothesisInvalid, HypothesisCommands.Grade(new GradeHypothesisRequest(Project, "1.0", id)).Refusal!.Code);
        Assert.Equal(RefusalCodes.HypothesisInvalid,
            HypothesisCommands.Grade(new GradeHypothesisRequest(Project, "1.0", id, "maybe")).Refusal!.Code);
    }

    [Fact]
    public void TheDecisionRecordAndQuestionLogAreGeneratedFromTheLedger()
    {
        var id = Add(Draft()).HypothesisId;
        Test(id, "PASS");
        LinkGdr(id);
        Decide(id, "passed");
        HypothesisCommands.AnswerQuestion(new AnswerHypothesisQuestionRequest(Project, "1.0", id, 1, "yes"));

        var decisions = HypothesisCommands.Report(new HypothesisReportRequest(Project, "1.0", "decisions"), TestActors.Person).Value!;
        var questions = HypothesisCommands.Report(new HypothesisReportRequest(Project, "1.0", "questions"), TestActors.Person).Value!;

        Assert.Equal(1, decisions.Count);
        Assert.Contains("H-1 passed: d>r", decisions.Text);
        Assert.Contains("Guide: GDR-8, Examples", decisions.Text);
        Assert.Contains("Is kadan a word? Answer: yes", questions.Text);
        Assert.DoesNotContain("Predicted", questions.Text);
        Assert.Equal(RefusalCodes.HypothesisInvalid, HypothesisCommands.AnswerQuestion(
            new AnswerHypothesisQuestionRequest(Project, "1.0", id, 2, "x")).Refusal!.Code);
    }

    [Fact]
    public void AnUnknownHypothesisIsNotFound()
    {
        var outcome = HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(Project, "1.0", "H-99",
            new HypothesisTestResult("PASS", 25, 60)), TestActors.Person);

        Assert.Equal(RefusalCodes.HypothesisNotFound, outcome.Refusal!.Code);
    }

    [Fact]
    public void EveryLookupSeeksAnIndexOnOneHundredHypotheses() =>
        SeedLedgerAndAssertIndexPlans(100);

    // No check may scan the ledger: plans prove the seeks, a loose timing bound the cost.
    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public void EveryLookupSeeksAnIndexAndStaysFastOnTenThousandHypotheses()
    {
        const int Count = 10_000;
        SeedLedgerAndAssertIndexPlans(Count);

        // Warm the store once so a timing measures the operation, not the first open of the process.
        Assert.True(HypothesisCommands.Neighbours(new HypothesisNeighboursRequest(Project, "1.0", "c7>x"), TestActors.Person).Succeeded);
        double Time(string name, Func<bool> act)
        {
            var clock = Stopwatch.StartNew();
            var ok = act();
            clock.Stop();
            output.WriteLine($"{name}: {clock.Elapsed.TotalMilliseconds:F1} ms on {Count + 1} hypotheses");
            Assert.True(ok, name);
            return clock.Elapsed.TotalMilliseconds;
        }
        var timings = new[]
        {
            Time("add", () => HypothesisCommands.Add(new AddHypothesisRequest(Project, "1.0", Draft(change: "new>x"))).Succeeded),
            Time("neighbour check", () => HypothesisCommands.Neighbours(
                new HypothesisNeighboursRequest(Project, "1.0", "c7>x", "e1"), TestActors.Person).Value!.Neighbours.Count > 0),
            Time("record test", () => Test("H-5000", "PASS").Succeeded),
            Time("link proposal and GDR", () => HypothesisCommands.Link(new LinkHypothesisRequest(Project, "1.0", "H-5000",
                ["proposal/new"], "GDR-8", "Examples")).Succeeded),
            Time("show one", () => HypothesisCommands.List(new ListHypothesesRequest(Project, "1.0", HypothesisId: "H-5000")).Succeeded),
            Time("decide with guard", () => Decide("H-5000", "superseded", by: "H-1").Succeeded),
            Time("page of fifty", () => HypothesisCommands.List(new ListHypothesesRequest(Project, "1.0", Limit: 50, Cursor: SIL.Motif.Contract.Responses.ResultPaging.Cursor(5000))).Succeeded),
        };
        // Loose on purpose: the plans prove the seeks, so this only catches gross slowdown on a loaded runner.
        Assert.All(timings, ms => Assert.True(ms < 10_000, $"{ms} ms"));
        // Reports and listing the whole ledger are O(n) by nature and run on demand, never inside a check.
        Time("decision report", () => HypothesisCommands.Report(new HypothesisReportRequest(Project, "1.0", "decisions", Path.Combine(_root, "decisions.md")), TestActors.Person).Succeeded);
        Time("question log", () => HypothesisCommands.Report(new HypothesisReportRequest(Project, "1.0", "questions", Path.Combine(_root, "questions.md")), TestActors.Person).Succeeded);
    }

    private void SeedLedgerAndAssertIndexPlans(int count)
    {
        Assert.True(Add(Draft()).HypothesisId == "H-1");
        using var database = ProjectMotifDatabase.Open(Project);
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var seed = connection.CreateCommand();
        seed.Transaction = transaction;
        seed.CommandText = $$"""
            WITH RECURSIVE n(i) AS (SELECT 2 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO Hypotheses (HypothesisId, Seq, Statement, Mechanism, ChangeText, Environment, Status, CreatedUtc, UpdatedUtc)
            SELECT 'H-' || i, i, 'statement', 'environment', 'c' || (i % 2000) || '>x', 'e' || (i % 7),
                   CASE i % 4 WHEN 0 THEN 'passed' WHEN 1 THEN 'failed' ELSE 'proposed' END, 'now', 'now' FROM n;
            INSERT INTO HypothesisProposals (HypothesisId, ProposalId, LinkedUtc)
            SELECT 'H-' || i, 'proposal/' || i, 'now' FROM (SELECT i FROM (WITH RECURSIVE m(i) AS (SELECT 2 UNION ALL SELECT i + 1 FROM m WHERE i < {{count}}) SELECT i FROM m));
            INSERT INTO HypothesisTests (HypothesisId, TestNumber, Verdict, PredictedForms, RuleHits, ControlHitsJson, Margin, RecordedUtc)
            SELECT 'H-' || i, 1, 'PASS', 25, 60, '{}', 40, 'now' FROM (WITH RECURSIVE m(i) AS (SELECT 2 UNION ALL SELECT i + 1 FROM m WHERE i < {{count}}) SELECT i FROM m);
            """;
        seed.ExecuteNonQuery();
        transaction.Commit();

        var probeId = count / 2;
        foreach (var (name, sql) in new[]
        {
            ("get by id", $"SELECT * FROM Hypotheses WHERE HypothesisId = 'H-{probeId}'"),
            ("next id", "SELECT COALESCE(MAX(Seq), 0) + 1 FROM Hypotheses"),
            ("neighbours", "SELECT * FROM Hypotheses WHERE ChangeText = 'c7>x' COLLATE NOCASE AND Environment = 'e1' COLLATE NOCASE ORDER BY Seq"),
            ("page", "SELECT * FROM Hypotheses ORDER BY Seq LIMIT 50 OFFSET 10"),
            ("deep page", $"SELECT * FROM Hypotheses ORDER BY Seq LIMIT 50 OFFSET {probeId}"),
            ("count", "SELECT COUNT(*) FROM Hypotheses WHERE 1 = 1"),
            ("page by status", "SELECT * FROM Hypotheses WHERE Status = 'passed' ORDER BY Seq LIMIT 50"),
            ("proposal to hypotheses", $"SELECT HypothesisId FROM HypothesisProposals WHERE ProposalId = 'proposal/{probeId}'"),
            ("proposals of hypothesis", $"SELECT ProposalId FROM HypothesisProposals WHERE HypothesisId = 'H-{probeId}'"),
            ("tests of hypothesis", $"SELECT * FROM HypothesisTests WHERE HypothesisId = 'H-{probeId}' ORDER BY TestNumber"),
        })
        {
            using var plan = connection.CreateCommand();
            plan.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using var reader = plan.ExecuteReader();
            var steps = new List<string>();
            while (reader.Read()) steps.Add(reader.GetString(3));
            output.WriteLine($"{name}: {string.Join(" | ", steps)}");
            Assert.DoesNotContain(steps, step => step.StartsWith("SCAN Hypotheses", StringComparison.Ordinal) &&
                !step.Contains("INDEX", StringComparison.Ordinal));
            Assert.DoesNotContain(steps, step => step.StartsWith("SCAN HypothesisProposals", StringComparison.Ordinal) &&
                !step.Contains("INDEX", StringComparison.Ordinal));
            Assert.DoesNotContain(steps, step => step.StartsWith("SCAN HypothesisTests", StringComparison.Ordinal));
        }
    }
}
