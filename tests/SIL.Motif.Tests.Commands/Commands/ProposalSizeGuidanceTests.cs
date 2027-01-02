using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ProposalSizeGuidanceTests(PristineProjectFixture pristine) : IDisposable
{
    private const string ProductVersion = "1.0";
    private readonly string _root = MachineScope.UniqueScratch("motif-size-guidance-");

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static readonly Lazy<Json.Schema.JsonSchema> ReportSchema = new(() =>
    {
        using var stream = typeof(ReportView).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.proposal-review-report.schema.json")!;
        return Json.Schema.JsonSchema.FromText(
            new StreamReader(stream).ReadToEnd(),
            new Json.Schema.BuildOptions { SchemaRegistry = new Json.Schema.SchemaRegistry() });
    });

    private string NewProject()
    {
        Directory.CreateDirectory(_root);
        var fwData = pristine.CopyProjectFile();
        var init = ProjectInitializationCommand.Initialize(new ProjectInitializationRequest(
            fwData,
            "Initialize this project to work with Motif Proposals, setting its parser to HermitCrab if it names none?"));
        Assert.True(init.Succeeded, init.Refusal?.Message);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwData), Path.Combine(_root, "managed"));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return fwData;
    }

    private static ProjectLocator Locator(string fwData) =>
        new(fwData, Path.GetFileNameWithoutExtension(fwData));

    private string CreateDraftWithOneOp(string fwData, string draftName)
    {
        var created = ProposalCommands.New(new NewDraftRequest(fwData, ProductVersion, draftName, null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var op = ProposalCommands.AddSetGloss(new AddSetGlossRequest(
            fwData, ProductVersion, draftName,
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "en", "gloss-" + draftName), TestActors.Person);
        Assert.True(op.Succeeded, op.Refusal?.Message);
        return created.Value!.ProposalId;
    }

    [Fact]
    public void ReadReturnsNullWhenNoFactsNoSizedOpenIssuesAndNoFinishedDrafts()
    {
        var fwData = NewProject();
        var draftId = CreateDraftWithOneOp(fwData, "only-draft");
        IssueCommands.Add(new AddIssueRequest(fwData, ProductVersion, "Unsized issue"), TestActors.Person);

        using var database = ProjectMotifDatabase.Open(fwData);
        var guidance = ProposalSizeGuidance.Read(database, Locator(fwData), draftId);
        Assert.Null(guidance);
    }

    [Fact]
    public void ReadFindsTrialWordsLargestUnresolvedOpenIssueAndOnlyFinishedDrafts()
    {
        var fwData = NewProject();
        var currentId = CreateDraftWithOneOp(fwData, "current");

        // Finished draft: has op, label, rationale.
        var readyId = CreateDraftWithOneOp(fwData, "ready-fix");
        DraftRationale.Author(fwData, "ready-fix", "Ready label", "Ready rationale.");

        // Unfinished drafts: missing rationale, missing label, empty ops.
        CreateDraftWithOneOp(fwData, "no-rationale");
        Assert.True(ProposalCommands.Label(new LabelRequest(fwData, ProductVersion, "no-rationale", "Label")).Succeeded);

        var noLabelId = CreateDraftWithOneOp(fwData, "no-label");
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(fwData, ProductVersion, noLabelId, "Rationale")).Succeeded);

        Assert.True(ProposalCommands.New(new NewDraftRequest(fwData, ProductVersion, "empty-draft", null), TestActors.Person).Succeeded);
        DraftRationale.Author(fwData, "empty-draft", "Empty label", "Empty rationale.");

        // Open issues: one resolved by current, one smaller, one closed, one label-sized.
        var bi1 = IssueCommands.Add(new AddIssueRequest(fwData, ProductVersion, "Resolved big", Size: 900), TestActors.Person).Value!.Item;
        var bi2 = IssueCommands.Add(new AddIssueRequest(fwData, ProductVersion, "Open target", Size: 120), TestActors.Person).Value!.Item;
        var bi3 = IssueCommands.Add(new AddIssueRequest(fwData, ProductVersion, "Closed huge", Size: 5000), TestActors.Person).Value!.Item;
        Assert.True(IssueCommands.Close(new CloseIssueRequest(fwData, ProductVersion, bi3.Id, Done: true), TestActors.Person).Succeeded);
        IssueCommands.Add(new AddIssueRequest(fwData, ProductVersion, "Labelled open", Labels: ["size:300"]), TestActors.Person);

        using var database = ProjectMotifDatabase.Open(fwData);
        new BacklogRepository(database).AddLink(currentId, BacklogLinkKinds.Resolves, bi1.RecordId, null, "person");

        var report = ValidReport() with
        {
            ChangeFacts = new TrialChangeFacts(
                [
                    new TrialKindCount(TrialChangeKind.NowRead, new TrialWordGroup(2, 10, []), null),
                    new TrialKindCount(TrialChangeKind.OtherGrammar, new TrialWordGroup(1, 5, []), null),
                ],
                []),
        };

        var guidance = ProposalSizeGuidance.Read(database, Locator(fwData), currentId, report);
        Assert.NotNull(guidance);
        Assert.Equal(15, guidance!.RunningWordsChanged);
        Assert.Equal("trial", guidance.RunningWordsFrom);
        Assert.Equal(new LargestOpenIssue("BI-4", 300, "Labelled open"), guidance.LargestOpenIssue);
        Assert.NotNull(guidance.FinishedDrafts);
        var finished = Assert.Single(guidance.FinishedDrafts!);
        Assert.Equal("ready-fix", finished.DraftName);
        Assert.Equal(readyId, finished.ProposalId);
        Assert.Equal("Ready label", finished.Label);
        Assert.Equal(1, finished.OperationCount);

        // Confirm bi2 wasn't accidentally picked over labelled bi4.
        Assert.NotEqual(bi2.Id, guidance.LargestOpenIssue!.Id);
    }

    [Fact]
    public void ReadReturnsNullRunningWordsWhenAnyChangedKindHasUnknownUses()
    {
        var fwData = NewProject();
        var currentId = CreateDraftWithOneOp(fwData, "current");
        var report = (ReportView)Create(typeof(ReportView));
        report = report with
        {
            ChangeFacts = new TrialChangeFacts(
                [
                    new TrialKindCount(TrialChangeKind.NowRead, new TrialWordGroup(2, 10, []), null),
                    new TrialKindCount(TrialChangeKind.OtherGrammar, new TrialWordGroup(1, null, []), null),
                ],
                []),
        };

        using var database = ProjectMotifDatabase.Open(fwData);
        var guidance = ProposalSizeGuidance.Read(database, Locator(fwData), currentId, report);
        Assert.Null(guidance);
    }

    [Theory]
    [InlineData(true, false, false, null)]
    [InlineData(false, true, true, null)]
    [InlineData(true, true, false, null)]
    [InlineData(false, false, false, 0L)]
    public void ReadFromTrialHandlesIncompleteNotComparedAndZeroChanges(
        bool incomplete, bool includeNotCompared, bool includeChanged, long? expectedWords)
    {
        var fwData = NewProject();
        var currentId = CreateDraftWithOneOp(fwData, "current");
        var kinds = new List<TrialKindCount>();
        if (includeChanged)
            kinds.Add(new TrialKindCount(TrialChangeKind.NowRead, new TrialWordGroup(2, 10, []), null));
        if (includeNotCompared)
            kinds.Add(new TrialKindCount(TrialChangeKind.NotCompared, new TrialWordGroup(1, 999, []), null));

        var report = ValidReport() with
        {
            ChangeFacts = new TrialChangeFacts(kinds, []) { Incomplete = incomplete },
        };

        using var database = ProjectMotifDatabase.Open(fwData);
        var guidance = ProposalSizeGuidance.Read(database, Locator(fwData), currentId, report);
        if (expectedWords is null)
            Assert.Null(guidance);
        else
        {
            Assert.NotNull(guidance);
            Assert.Equal(expectedWords, guidance!.RunningWordsChanged);
            Assert.Equal("trial", guidance.RunningWordsFrom);
        }
    }

    [Fact]
    public void ReadDoesNotPullCountsFromOtherReportWhenChangeFactsNullOrIntentDigestStale()
    {
        var fwData = NewProject();
        var proposalId = CreateDraftWithOneOp(fwData, "prop");
        var projectKey = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(Locator(fwData));
        var storedReport = ValidReport() with
        {
            Pins = ValidReport().Pins with { ProjectKey = projectKey, ProposalId = proposalId, IntentDigest = "sha256:old" },
            ChangeFacts = new TrialChangeFacts(
                [new TrialKindCount(TrialChangeKind.NowRead, new TrialWordGroup(2, 42, []), null)],
                []),
        };
        var summaryJson = JsonSerializer.Serialize(storedReport, ReviewJson.Options);
        var summaryDigest = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(summaryJson)));

        using (var database = ProjectMotifDatabase.Open(fwData))
        {
            using var connection = database.OpenConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO ReviewReports (
                    ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest,
                    SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc, IsDeltaIndexed
                ) VALUES ('rep-1', $project, $proposal, 'job-1', 'sha256:m', $json, $digest, '[]', 0, 0, '2026-01-01T00:00:00Z', 0);
                """;
            cmd.Parameters.AddWithValue("$project", projectKey);
            cmd.Parameters.AddWithValue("$proposal", proposalId);
            cmd.Parameters.AddWithValue("$json", summaryJson);
            cmd.Parameters.AddWithValue("$digest", summaryDigest);
            cmd.ExecuteNonQuery();

            // Older report with null ChangeFacts must not pull counts from rep-1.
            var olderReport = ValidReport() with { ChangeFacts = null };
            Assert.Null(ProposalSizeGuidance.Read(database, Locator(fwData), proposalId, olderReport));

            // Stale IntentDigest must not reuse rep-1 counts.
            Assert.Null(ProposalSizeGuidance.Read(database, Locator(fwData), proposalId, report: null, intentDigest: "sha256:new"));

            // Matching IntentDigest reuses rep-1 counts.
            var matched = ProposalSizeGuidance.Read(database, Locator(fwData), proposalId, report: null, intentDigest: "sha256:old");
            Assert.NotNull(matched);
            Assert.Equal(42, matched!.RunningWordsChanged);
            Assert.Equal("trial", matched.RunningWordsFrom);
        }
    }

    [Fact]
    public void ReadFinishedDraftsIgnoresRecordLabelWhenDraftLabelIsBlank()
    {
        var fwData = NewProject();
        var currentId = CreateDraftWithOneOp(fwData, "current");
        var reopenedId = CreateDraftWithOneOp(fwData, "reopened");
        DraftRationale.Author(fwData, "reopened", "Committed label", "Has rationale.");

        using var database = ProjectMotifDatabase.Open(fwData);
        using (var connection = database.OpenConnection())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT DraftJson FROM Proposals WHERE ProposalId = $id;";
            cmd.Parameters.AddWithValue("$id", reopenedId);
            var json = (string)cmd.ExecuteScalar()!;
            var draft = ProposalCommands.DeserializeDraft(json);
            draft.Label = "   ";
            var updated = ProposalCommands.SerializeDraft(draft);

            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE Proposals SET DraftJson = $json, Label = 'Committed label' WHERE ProposalId = $id;";
            update.Parameters.AddWithValue("$json", updated);
            update.Parameters.AddWithValue("$id", reopenedId);
            update.ExecuteNonQuery();
        }

        Assert.Null(ProposalSizeGuidance.Read(database, Locator(fwData), currentId));
    }

    [Fact]
    public void BoundedSummaryCapsAndNeverRefusesLargeSizeGuidance()
    {
        var report = ValidReport();
        var hugeDrafts = Enumerable.Range(1, 40)
            .Select(i => new FinishedDraftSummary(
                $"draft-{i:D2}-" + new string('x', 80),
                $"P-{i:D4}",
                $"Very long label {i} " + new string('y', 200),
                i))
            .ToArray();
        var guidance = new SizeGuidance
        {
            RunningWordsChanged = 12,
            RunningWordsFrom = "trial",
            LargestOpenIssue = new LargestOpenIssue("BI-42", 1200, "Huge title " + new string('z', 500)),
            FinishedDrafts = hugeDrafts,
        };
        var available = new AvailableTrialResult(report) { SizeGuidance = guidance };

        var projected = BoundedReviewSummary.Project(
            available, alerts: null, facts: null, page: null, coverageNotice: null, request: null,
            BoundedReviewSummary.SummaryBudget.Default(ProposalTrialRequest.DefaultLimit));
        Assert.Null(projected.Refusal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(projected.Json!) <= ProposalTrialRequest.BudgetBytes);
        var node = JsonNode.Parse(projected.Json!)!.AsObject();
        if (node["sizeGuidance"] is JsonObject sg && sg["finishedDrafts"] is JsonArray shown)
        {
            Assert.True(shown.Count <= 5);
            Assert.True(sg["finishedDraftsOmitted"]!.GetValue<int>() > 0);
        }
    }

    [Fact]
    public void FinalizeReportsGuidanceAndNeverRefusesASmallProposal()
    {
        var fwData = NewProject();
        var smallId = CreateDraftWithOneOp(fwData, "tiny-fix");
        DraftRationale.Author(fwData, "tiny-fix", "Tiny fix", "Fixes a small word.");

        CreateDraftWithOneOp(fwData, "waiting-draft");
        DraftRationale.Author(fwData, "waiting-draft", "Waiting fix", "Ready to join.");

        var smallIssue = IssueCommands.Add(new AddIssueRequest(fwData, ProductVersion, "Tiny issue", Size: 4), TestActors.Person).Value!.Item;
        IssueCommands.Add(new AddIssueRequest(fwData, ProductVersion, "Huge open issue", Size: 2500), TestActors.Person);

        using (var database = ProjectMotifDatabase.Open(fwData))
        {
            new BacklogRepository(database).AddLink(smallId, BacklogLinkKinds.Resolves, smallIssue.RecordId, null, "person");
        }

        var finalized = DraftRationale.Finalize(new FinalizeRequest(fwData, ProductVersion, "tiny-fix"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.NotNull(finalized.Value!.SizeGuidance);
        var guidance = finalized.Value.SizeGuidance!;
        Assert.Equal(4, guidance.RunningWordsChanged);
        Assert.Equal("issue", guidance.RunningWordsFrom);
        Assert.Equal(new LargestOpenIssue("BI-2", 2500, "Huge open issue"), guidance.LargestOpenIssue);
        var waiting = Assert.Single(guidance.FinishedDrafts!);
        Assert.Equal("waiting-draft", waiting.DraftName);
    }

    [Fact]
    public void BoundedSummaryAndTrialPageIncludeSizeGuidanceWithinTwentyFiveLines()
    {
        var report = ValidReport();
        var guidance = new SizeGuidance
        {
            RunningWordsChanged = 12,
            RunningWordsFrom = "trial",
            LargestOpenIssue = new LargestOpenIssue("BI-42", 1200, "Large"),
            FinishedDrafts = [new FinishedDraftSummary("fix-a", "P-2", "Fix A", 1)],
        };
        var available = new AvailableTrialResult(report) { SizeGuidance = guidance };

        // Validate serialized AvailableTrialResult against the published schema.
        var wireJson = JsonSerializer.Serialize<TrialReviewResult>(available, ReviewJson.Options);
        using (var doc = JsonDocument.Parse(wireJson))
        {
            var schemaResult = ReportSchema.Value
                .Evaluate(doc.RootElement, new Json.Schema.EvaluationOptions { OutputFormat = Json.Schema.OutputFormat.List });
            Assert.True(schemaResult.IsValid, string.Join("; ", (schemaResult.Details ?? [])
                .Where(d => !d.IsValid && d.Errors is not null)
                .Select(d => d.InstanceLocation + " " + d.EvaluationPath + " " + string.Join(",", d.Errors!.Values))));
        }

        var projected = BoundedReviewSummary.Project(
            available, alerts: null, facts: null, page: null, coverageNotice: null, request: null,
            BoundedReviewSummary.SummaryBudget.Default(ProposalTrialRequest.DefaultLimit));
        Assert.Null(projected.Refusal);
        var summaryNode = JsonNode.Parse(projected.Json!)!.AsObject();
        Assert.Equal(12, summaryNode["sizeGuidance"]!["runningWordsChanged"]!.GetValue<long>());
        Assert.Equal("BI-42", summaryNode["sizeGuidance"]!["largestOpenIssue"]!["id"]!.GetValue<string>());
        Assert.Equal("fix-a", summaryNode["sizeGuidance"]!["finishedDrafts"]![0]!["draftName"]!.GetValue<string>());

        var fwData = NewProject();
        using var source = new TrialPage.Source(fwData, report, new(null, "No alerts."), new(null),
            TestActors.Person, coverageNotice: null, ProposalTrialRequest.DefaultLimit, guidance);
        var page = source.Build(0);
        var lines = TrialPage.Lines(page).ToArray();
        Assert.InRange(lines.Length, 1, ShortPageLines.MostLines);
        Assert.Contains(lines, line => line.Contains("Size: 12 running words changed; largest open BI-42 (1200); finished draft: fix-a.", StringComparison.Ordinal));
    }

    private static ReportView ValidReport()
    {
        var emptyCoverage = new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []);
        var summary = new ReviewSummary(
            "No red flags means only 'not bad', never 'good'.", [],
            new IncompleteSummary("Incomplete", 0, 0, new IncompleteSide(0, 0, []), new IncompleteSide(0, 0, []), [], 0),
            new WordformSummary(1, new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), 0, 0),
            new ApprovedSummary(0, 0, 0, 0, 0),
            new CoverageSummary(0, emptyCoverage, emptyCoverage, null),
            new CoverageSummary(0, emptyCoverage, emptyCoverage, null),
            [], new NegativeSummary(0, 0, 0, 0), new ParserWorkChange(),
            new WarningSummary(0, 0, 0), [], new EffectsSummary(null, false), []);

        return new ReportView("motif.proposal-review-report", 1, "r1", "d1", DetailLevel.Summary,
            new ReportPins("p", "prop", null, "intent", null, [], "j",
                new BaselineToken("p", "sha256:" + new string('a', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                new CandidatePin("c", null, null), null, [], 0, null, null, new WarningCheckPins(null, null), [], "m", "review-v13"),
            new Freshness(FreshnessRelation.Current, []),
            summary,
            [.. Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Complete, [], 0))],
            [], DetailAvailability.Available, [], null, null, null, []);
    }

    private static object Create(Type type)
    {
        if (type == typeof(BaselineToken)) return new BaselineToken("project", "sha256:" + new string('a', 64), "v1",
            "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        if (type == typeof(string)) return "test";
        if (type == typeof(long)) return 1L;
        if (type == typeof(int)) return 1;
        if (type == typeof(double)) return 1d;
        if (type == typeof(bool)) return false;
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0)!;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        if (type == typeof(ReadTarget)) return new ReadTarget(TargetKind.Resource, "test", "motif://test", null, null);
        if (type == typeof(EvidencePin)) return Create(typeof(SetEvidencePin));
        if (type == typeof(FlagFacts) || type == typeof(ParserWorkChange)) return new ParserWorkChange();
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters().Select(parameter =>
            Nullable.GetUnderlyingType(parameter.ParameterType) is not null ||
            new NullabilityInfoContext().Create(parameter).ReadState == NullabilityState.Nullable
                ? null : Create(parameter.ParameterType)).ToArray());
    }
}
