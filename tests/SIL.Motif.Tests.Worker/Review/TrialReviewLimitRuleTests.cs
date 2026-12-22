using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;
using Xunit;

using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Tests.Worker.Review;

/// <summary>The review parser-work comparison across before and after evidence parsed under different time limits.</summary>
public sealed class TrialReviewLimitRuleTests : IDisposable
{
    private const string Executable = "sha256:executable";
    private readonly string _root = MachineScope.UniqueScratch("motif-review-limits-");

    public TrialReviewLimitRuleTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ABeforeLimitBelowTheAfterLimitStaysComparable()
    {
        var change = Compare(beforeMs: 1000, afterMs: 3000);
        Assert.Equal(WorkComparison.Comparable, change.Comparison);
        Assert.DoesNotContain("parser-settings-mismatch", change.ReasonCodes);
    }

    [Fact]
    public void ABeforeLimitAboveTheAfterLimitIsAMismatch() =>
        Assert.Contains("parser-settings-mismatch", Compare(beforeMs: 5000, afterMs: 3000).ReasonCodes);

    [Fact]
    public void ATimedOutBeforeWordUnderASmallerLimitIsAMismatch() =>
        Assert.Contains("parser-settings-mismatch", Compare(beforeMs: 1000, afterMs: 3000, beforeOutcome: "timed-out").ReasonCodes);

    [Fact]
    public void AWorkCappedBeforeWordAtEqualLimitsStaysComparable()
    {
        var change = Compare(beforeMs: 3000, afterMs: 3000, beforeOutcome: "capped");
        Assert.DoesNotContain("parser-settings-mismatch", change.ReasonCodes);
    }

    [Fact]
    public void ADifferentWorkLimitOrThreadCountIsStillAMismatch()
    {
        Assert.Contains("parser-settings-mismatch",
            Compare(beforeMs: 1000, afterMs: 3000, beforeWorkLimit: new ParserWorkLimit(100)).ReasonCodes);
        Assert.Contains("parser-settings-mismatch", Compare(beforeMs: 1000, afterMs: 3000, beforeThreads: 2).ReasonCodes);
    }

    [Theory]
    [InlineData(1000, 1000, "analysed", true)]
    [InlineData(1000, 3000, "analysed", true)]
    [InlineData(1000, 3000, "capped", true)]
    [InlineData(1000, 3000, "timed-out", false)]
    [InlineData(3000, 1000, "analysed", false)]
    [InlineData(null, null, "analysed", true)]
    [InlineData(null, 3000, "analysed", false)]
    [InlineData(1000, null, "analysed", false)]
    public void ParserTimeLimitRuleChecksStoredLimitAndTimeoutOutcome(
        int? storedMs, int? currentMs, string outcome, bool expected)
    {
        var words = new[] { new AssessedWord("cat", outcome, []) { IsIncomplete = outcome is "timed-out" or "capped" } };

        Assert.Equal(expected, ParserTimeLimitRule.StoredServes(storedMs, currentMs, words));
    }

    [Theory]
    [InlineData("analysed", false, true, false)]
    [InlineData("capped", true, false, true)]
    [InlineData("memory-capped", false, true, true)]
    public void ParserTimeLimitRuleReadsTheTimeoutInTheParsersEvidence(string outcome, bool capped, bool timedOut,
        bool expected)
    {
        var words = new[] { new AssessedWord("cat", outcome, []) { Morphology = Evidence(capped, timedOut) } };

        Assert.Equal(expected, ParserTimeLimitRule.StoredServes(1000, 3000, words));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStoppedWordWhoseEvidenceTimedOutCountsAsATimedOutWord(bool timedOut)
    {
        using var database = OpenDatabase();
        var token = new BaselineToken("project", "sha256:" + new string('a', 64), "projection-1",
            "2020-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        Record(database, "stored", token, 1000, ParserWorkLimit.Default, 1, "capped", Evidence(true, timedOut));

        Assert.Equal(timedOut, new AssessmentRepository(database).HasTimedOutWord("stored"));
    }

    private static ParseWordEvidence Evidence(bool capped, bool timedOut) =>
        new("s", 0, "cat", 1, capped, timedOut, false, [], []);

    [Fact]
    public void SelectionParsingLimitsRejectsAnExplicitTimeLimitWithUnboundedWork()
    {
        var unboundedExplicit = new SIL.Motif.Contract.Requests.SelectionParsingLimits(
            ParserWorkLimit.Unbounded, SIL.Motif.Contract.Requests.SelectionTimeLimitMode.Explicit, 2500);
        var unboundedEstimated = new SIL.Motif.Contract.Requests.SelectionParsingLimits(
            ParserWorkLimit.Unbounded, SIL.Motif.Contract.Requests.SelectionTimeLimitMode.Estimated, null);
        var finiteExplicit = new SIL.Motif.Contract.Requests.SelectionParsingLimits(
            new ParserWorkLimit(5000), SIL.Motif.Contract.Requests.SelectionTimeLimitMode.Explicit, 2500);

        Assert.NotNull(unboundedExplicit.ValidationError());
        Assert.Null(unboundedEstimated.ValidationError());
        Assert.Null(finiteExplicit.ValidationError());
    }

    private WorkChange Compare(int beforeMs, int afterMs, string beforeOutcome = "analysed",
        ParserWorkLimit? beforeWorkLimit = null, int beforeThreads = 1)
    {
        using var database = OpenDatabase();
        var token = new BaselineToken("project", "sha256:" + new string('a', 64), "projection-1",
            "2020-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        Record(database, "before", token, beforeMs, beforeWorkLimit ?? ParserWorkLimit.Default, beforeThreads, beforeOutcome);
        Record(database, "after", token, afterMs, ParserWorkLimit.Default, 1, "analysed");
        var evidence = new ParseWordEvidence("s", 0, "cat", 1, false, false, false, [], []);
        var observation = new TrialReviewObservation("k", "cat", "analysed", evidence);
        var ledger = new TrialReviewLedger("job", new ReviewInputReference("x"), [observation], [observation], []);
        var inputs = new FrozenReviewInputs("project", "proposal", "scope", "manifest", Executable, [], [],
            [new ReviewPlannedCase("k", "w", "cat", null, null, [], [])]);
        var input = new TrialJobInput("{}", null,
            ReviewBaselines: [new ReviewBaselinePartition(null, ["k"], ["before"])], ReviewCounterSemantics: 1);
        var result = JsonSerializer.Serialize(new
        {
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition(null, ["k"], ["after"]) },
        }, MotifJson.CreateOptions());

        var work = TrialReviewWork.Read(database, input, result, inputs, token, ledger);

        Assert.NotNull(work);
        return ReviewWorkComparison.Compare(work!);
    }

    private static void Record(MotifDatabase database, string id, BaselineToken token, int limitMs,
        ParserWorkLimit workLimit, int threads, string outcome, ParseWordEvidence? morphology = null)
    {
        var word = new AssessedWord("cat", outcome, [])
        {
            ParserWork = 100, IsIncomplete = outcome is "timed-out" or "capped", Morphology = morphology,
        };
        var descriptor = new SelectionDescriptor([], ["cat"], false, false, null, null, ["cat"],
            Selection.Create("project", ["cat"]).Sha256, [new("pasted-words", 1)]);
        descriptor = descriptor with { DescriptorSha256 = SelectionDescriptorDigest.Compute(descriptor) };
        var retained = new RetainedInvocationRecord(id, "different-inputs", token, "C:/managed/b", "C:/managed/b/p.fwdata",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, descriptor, "pangloss",
            "{\"words\":\"all\"}", "sha256:scope", id, [new RetainedInvocationMember("Coverage", id)]);
        var record = new NewAssessmentRecord(id, null, null, "pangloss", "Coverage", "{\"words\":\"all\"}", "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("project", ["cat"]), "none", "1"),
            JsonSerializer.Serialize(token), "sha256:outcome", "sha256:semantic", "sha256:source", "fingerprint", "pipeline", 0,
            new AssessmentRecordMaterial.Words([word], new BatchInvocationEvidence(
                id, "source.fwdata", "sha256:source", Executable, "words.txt", "sha256:words", "rows.tsv", "sha256:rows",
                "stderr.txt", "sha256:stderr", limitMs, workLimit, threads)));
        new RetainedInvocationRepository(database).Record(retained, [record]);
    }

    private MotifDatabase OpenDatabase() => MotifDatabase.OpenOwned(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".motif.db"),
        new ProjectLocator(Path.Combine(_root, "p.fwdata"), "project"), MotifSchema.CurrentSchema, new Version(1, 0));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
    }
}
