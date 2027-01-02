using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Parsimony;

public sealed class ParsimonySummaryLimitTests : IDisposable
{
    private static readonly string ProjectId = CanonicalId.FromGuid(Guid.NewGuid()).Value;
    private readonly string _root = Path.Combine(TestTempDirectory.RunRoot, "ParsimonyLimit", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void TheStartingLimitsAreTheOnesPeopleAgreed()
    {
        var expected = new Dictionary<string, (long, int?)>
        {
            ["P-adhoc-duplicate"] = (0, null), ["P-allo-duplicate-form"] = (10, 1), ["P-allo-repeated-form"] = (5, null),
            ["P-entry-duplicate"] = (10, 1), ["P-gloss-echoes-form"] = (10, 1), ["P-msa-no-category"] = (10, 1),
            ["P-statement-unused"] = (5, 20), ["P-env-duplicate"] = (3, null), ["P-env-literal-host"] = (10, 10),
            ["P-feature-few-carriers"] = (5, null), ["P-tag-polarity-majority"] = (3, null),
            ["P-variant-same-shape"] = (0, null), ["P-lexeme-near-duplicate"] = (10, 1),
            ["R-allo-unconditioned"] = (3, 5), ["P-allo-alternation-family"] = (10, 5),
        };

        Assert.Equal(expected.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            ParsimonyWarningLimits.Defaults.Select(pair => KeyValuePair.Create(pair.Key,
                (pair.Value.Count, pair.Value.Percent))));
    }

    [Theory]
    [InlineData("P-allo-duplicate-form", 4, 3, 1)]
    [InlineData("P-entry-duplicate", 4, 3, 1)]
    [InlineData("P-env-duplicate", 4, 3, 1)]
    [InlineData("P-lexeme-near-duplicate", 4, 3, 1)]
    [InlineData("P-variant-same-shape", 4, 3, 1)]
    // These count findings, whatever number each finding carries.
    [InlineData("P-allo-repeated-form", 2, 3, 1)]
    [InlineData("P-tag-polarity-majority", 2, 3, 1)]
    public void ARuledFindingTakesItsOwnShareOutOfTheCount(string measureId, long counted, int ruledNumber, long left)
    {
        var findings = new[] { Finding(measureId, ruledNumber), Finding(measureId, 1) };

        var answer = Answer(Result(measureId, counted, findings), Keep(findings[0]));

        Assert.Equal((left, counted - left), (answer.Count, answer.Suppressed));
        Assert.Equal(findings[1].FindingId, Assert.Single(answer.First).FindingId);
    }

    [Fact]
    public void AnEntryStaysCountedWhileAnUnruledFamilyStillHoldsIt()
    {
        const string measureId = "P-allo-alternation-family";
        var findings = new[] { Finding(measureId, 2, "a"), Finding(measureId, 2, "b"), Finding(measureId, 1, "c") };
        var result = Result(measureId, 4, findings) with
        {
            FamilyEntries = new Dictionary<string, IReadOnlyList<string>>
            {
                ["a"] = ["one", "two"], ["b"] = ["two", "three"], ["c"] = ["four"],
            },
        };

        var answer = Answer(result, Keep(findings[0]));

        Assert.Equal((3L, 1L), (answer.Count, answer.Suppressed));
        Assert.Equal(0L, answer.AgentSuppressed);
    }

    [Fact]
    public void AgentRulingIsCountedApartFromPersonRulingInSummary()
    {
        const string measureId = "P-allo-repeated-form";
        var findings = new[] { Finding(measureId, 1, "a"), Finding(measureId, 1, "b"), Finding(measureId, 1, "c") };
        var personKeep = Judgment(findings[0], [], new JudgmentActor(JudgmentActorKind.Human, "cli:person"));
        var agentKeep = Judgment(findings[1], [], new JudgmentActor(JudgmentActorKind.Agent, "mcp:lane/a/1"));

        var answer = Answer(Result(measureId, 3, findings), [personKeep, agentKeep]);

        Assert.Equal(1L, answer.Count);
        Assert.Equal(1L, answer.Suppressed);
        Assert.Equal(1L, answer.AgentSuppressed);
        Assert.Equal(findings[2].FindingId, Assert.Single(answer.First).FindingId);
    }

    [Fact]
    public void ACountItsFindingsDoNotAddUpToIsNotAvailableRatherThanANumber()
    {
        const string measureId = "P-env-duplicate";
        var findings = new[] { Finding(measureId, 3) };

        var answer = Answer(Result(measureId, 9, findings), Keep());

        Assert.Equal(ParsimonyMeasureStatus.NotAvailable, answer.Status);
        Assert.Null(answer.Count);
        Assert.Null(answer.OverLimit);
        Assert.Contains("cannot be trusted", answer.Detail);
    }

    [Fact]
    public void AFindingTwoRulingsNameStaysCountedAndSaysSo()
    {
        var findings = new[] { Finding("P-allo-repeated-form", 1) };

        var answer = Answer(Result("P-allo-repeated-form", 1, findings), Keep(findings[0], findings[0]));

        Assert.Equal(1L, answer.Count);
        Assert.Equal("unresolved", Assert.Single(answer.First).State);
    }

    [Fact]
    public async Task RulingsThatConflictOrCannotBeReadAreReported()
    {
        var finding = Finding("P-env-duplicate", 1);
        var first = Judgment(finding, []);
        JudgmentPredecessor[] parent = [new(first.RevisionId, HumanJudgmentCodec.LogicalDigest(first))];
        var judgments = Judgments([first,
            first with { RevisionId = NewId(), Replaces = parent, Reason = "one" },
            first with { RevisionId = NewId(), Replaces = parent, Reason = "other" }]) with
        {
            Unavailable = [new("record", null, "The record could not be read.", "sha256:" + new string('c', 64),
                "parse", null, "Record")],
        };

        var result = await ParsimonySummaryRunner.RunAsync(new PartialReadInvoker(), Request(Project(1)) with
        {
            Judgments = judgments,
        });

        Assert.Contains(result.Summary!.UnresolvedRulings, row => row.State == "conflict");
        Assert.Contains(result.Summary.UnresolvedRulings, row => row.Reason == "The record could not be read.");
    }

    [Fact]
    public async Task AProjectReadInPartHasNoCounts()
    {
        var result = await ParsimonySummaryRunner.RunAsync(new PartialReadInvoker(), Request(Project(1)));

        Assert.Equal(ParsimonyWarningLimits.Defaults.Keys, result.Summary!.Checks.Select(check => check.MeasureId));
        Assert.All(result.Summary.Checks, check =>
        {
            Assert.Equal(ParsimonyMeasureStatus.NotAvailable, check.Status);
            Assert.Null(check.Count);
            Assert.Null(check.OverLimit);
            Assert.Contains("writing systems", check.Detail);
        });
    }

    [Fact]
    public async Task APublishedBaselineIsHeldWhileTheParserReadsIt()
    {
        var managed = Path.Combine(_root, "managed");
        var folder = Directory.CreateDirectory(Path.Combine(managed, "baselines", "one")).FullName;
        var project = Path.Combine(folder, "project.fwdata");
        File.WriteAllText(project, "<languageproject />");
        var parser = new LockProbingInvoker(MotifDataPaths.AssessmentSources(managed));

        await ParsimonySummaryRunner.RunAsync(parser, Request(project));

        Assert.False(parser.ReleaseCouldRun);
        using var release = AssessmentRunLock.CreateSharedSourceLock(MotifDataPaths.AssessmentSources(managed),
            exclusive: true);
        Assert.True(release.TryAcquire());
    }

    [Fact]
    public async Task OnlyAnAutomaticRunSkipsAGrammarAboveTheEntryLimit()
    {
        var parser = new RefusingInvoker();
        var large = Project(ParsimonySummaryRunner.AutomaticEntryLimit + 1);

        var automatic = await ParsimonySummaryRunner.RunAsync(parser, Request(large) with { Automatic = true });
        Assert.StartsWith("not checked", automatic.Summary!.NotCheckedReason);
        Assert.Empty(automatic.Summary.Checks);
        Assert.Equal(0, parser.Calls);

        var requested = await ParsimonySummaryRunner.RunAsync(parser, Request(large));
        Assert.NotNull(requested.Failure);
        Assert.Equal(1, parser.Calls);
    }

    [Fact]
    public async Task AnAutomaticRunChecksAGrammarAtTheEntryLimit()
    {
        var parser = new RefusingInvoker();

        await ParsimonySummaryRunner.RunAsync(parser,
            Request(Project(ParsimonySummaryRunner.AutomaticEntryLimit)) with { Automatic = true });

        Assert.Equal(10_000, ParsimonySummaryRunner.AutomaticEntryLimit);
        Assert.Equal(1, parser.Calls);
    }

    [Theory]
    [InlineData(10, 1, 500L, 10)]
    [InlineData(10, 1, 5000L, 50)]
    [InlineData(5, 20, 58L, 11)]
    [InlineData(5, 20, null, 5)]
    public void ALimitWithAPercentageAllowsTheLargerOfTheTwo(int count, int percent, long? checkedItems, long allowed) =>
        Assert.Equal(allowed, new ParsimonyWarningLimit(count, percent).For(checkedItems));

    private static ParsimonySummaryRequest Request(string project) => new(project,
        new BaselineToken("sample", "sha256:" + new string('a', 64), "1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64)), Judgments([]));

    private string Project(int entries)
    {
        Directory.CreateDirectory(_root);
        var project = Path.Combine(_root, $"{Guid.NewGuid():N}.fwdata");
        File.WriteAllText(project, "<languageproject>" +
            string.Concat(Enumerable.Repeat("<rt class=\"LexEntry\" />", entries)) + "</languageproject>");
        return project;
    }

    private static string NewId() => CanonicalId.FromGuid(Guid.NewGuid()).Value;

    private static ParsimonyFinding Finding(string measureId, int number, string? family = null)
    {
        var id = NewId();
        return new(measureId + ":" + id, measureId, ParsimonyAxis.Parsimony, ParsimonyTier.Static,
            new ParsimonyFindingAttachment(ParsimonyAttachmentKind.AuthoredObject, id,
                ParsimonyAuthoredObjectKind.Allomorph), family, new ParsimonyMeasureNumber(number, number, "items"),
            new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.RankedOnly, null, "1"),
            "sha256:" + new string('1', 64), [], "P-test", [], ParsimonyVerification.NotRun);
    }

    private static ParsimonyMeasureResult Result(string measureId, long counted, IReadOnlyList<ParsimonyFinding> findings) =>
        new(new ParsimonyMeasureRun(measureId, ParsimonyMeasureStatus.Computed, 100, counted, "items",
            new ParsimonyMeasureNumber(counted, 100, "items"), counted / 100d, null), findings);

    private static HumanJudgment Judgment(ParsimonyFinding finding, JudgmentPredecessor[] replaces,
        JudgmentActor? actor = null) =>
        new(ProjectId, NewId(), NewId(), replaces, new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAffixAllomorph", finding.AttachesTo.Identity)),
            finding.MeasureId, ParsimonyDispositionKind.Keep, finding.EvidenceDigest,
            MeasureCatalog.Find(finding.MeasureId)!.QueryId!, "item", "Item"), "kept",
            actor ?? new JudgmentActor(JudgmentActorKind.Human, "cli:person"));

    private static HumanJudgment[] Keep(params ParsimonyFinding[] findings) =>
        findings.Select(finding => Judgment(finding, [])).ToArray();

    private static HumanJudgmentLineageProjection Judgments(IReadOnlyList<HumanJudgment> values) =>
        JudgmentLineageResolver.Resolve(new HumanJudgmentProjectSnapshot(ProjectId,
            HumanJudgmentFieldCapability.Available, "available", values.Select(value => new StoredHumanJudgment(
                value.RevisionId, value, HumanJudgmentCodec.LogicalDigest(value), HumanJudgmentCodec.Format(value).Data,
                HumanJudgmentCodec.VisibleId(value.JudgmentId), "Record", [])).ToArray(), [],
            "sha256:" + new string('a', 64)));

    private static ParsimonyCheckSummary Answer(ParsimonyMeasureResult result, HumanJudgment[] rulings) =>
        ParsimonySummaryRunner.Answer(result.Run.MeasureId, result,
            ParsimonyDispositionQuery.Project("facts-only", null, "sha256:" + new string('b', 64), result.Findings,
                Judgments(rulings)), new ParsimonyWarningLimit(0), finding => finding.FindingId);

    private sealed class PartialReadInvoker : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null) => Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Completed(string.Empty,
            "warning: Writing-system data for FieldWorks project 'p' could not be read.", TimeSpan.Zero));
    }

    private sealed class LockProbingInvoker(string sources) : IPanGlossInvoker
    {
        public bool ReleaseCouldRun { get; private set; } = true;

        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            ReleaseCouldRun = await Task.Run(() =>
            {
                using var release = AssessmentRunLock.CreateSharedSourceLock(sources, exclusive: true);
                return release.TryAcquire();
            }, cancellationToken);
            return new PanGlossOutcome.Unavailable("no parser");
        }
    }

    private sealed class RefusingInvoker : IPanGlossInvoker
    {
        public int Calls { get; private set; }

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null)
        {
            Calls++;
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Unavailable("no parser"));
        }
    }
}
