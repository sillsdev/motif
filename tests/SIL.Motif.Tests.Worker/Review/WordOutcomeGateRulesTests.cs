using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class WordOutcomeGateRulesTests : IDisposable
{
    private const string Form = "11111111-1111-1111-1111-111111111111";
    private const string Msa = "33333333-3333-3333-3333-333333333333";

    private readonly string _root = MachineScope.UniqueScratch("motif-outcome-rules-");
    private readonly MotifDatabase _database;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");

    public WordOutcomeGateRulesTests()
    {
        Directory.CreateDirectory(_root);
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"),
            new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project"), MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", _proposal.Value);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static ParseWordEvidence Evidence(bool capped = false, params string[] unavailable) =>
        new("pangloss.parse-analysis", 0, "word", 0, capped, false, false,
            [new ParseAnalysis([new ParseMorph(Form, Msa, null, null)])], unavailable);

    private static AssessedWord Word(string outcome, ParseWordEvidence evidence) =>
        new(evidence.Word, outcome, []) { Morphology = evidence };

    private static readonly ReviewPlannedCase Planned = new("case", "wk", "word", "en", null, [], []);

    [Theory]
    [InlineData("memory-capped", "memory-limit", "The parser reached the word's memory limit.")]
    [InlineData("capped", "work-limit", "The parser reached the word's work limit.")]
    public void AStoppedWordNamesTheLimitThatStoppedIt(string outcome, string reason, string detail)
    {
        var delta = SparseReportHydrator.ClassifyCase(Planned, Word("analysed", Evidence()), Word(outcome, Evidence(capped: true)))!;

        Assert.Equal([reason], delta.After.StopReasons);
        Assert.Contains(detail, delta.After.StopDetails!);
    }

    [Fact]
    public void AKilledWordIsNotMeasured()
    {
        var word = Word("killed", Evidence());

        var delta = SparseReportHydrator.ClassifyCase(Planned, Word("analysed", Evidence()), word)!;
        var observation = new TrialReviewObservation("case", "word", "killed", word.Morphology);

        Assert.Equal(Completion.NotMeasured, delta.After.Completion);
        Assert.Equal(["parser-killed"], delta.After.StopReasons);
        Assert.Null(delta.After.Parsed);
        Assert.Null(delta.Changed);
        Assert.Equal(Completion.NotMeasured, observation.Completion);
        Assert.Equal(["parser-killed"], observation.StopReasons);
    }

    [Fact]
    public void AKilledWordIsNotCompleteEvenWhenItsShapeWasRejected()
    {
        var rejected = Evidence() with { InvalidShape = true, Analyses = [] };

        Assert.True(TrialReviewEvidence.IsWordComplete(Word("skipped-inventory", rejected)));
        Assert.False(TrialReviewEvidence.IsWordComplete(Word("killed", rejected)));
    }

    [Fact]
    public async Task ATrialDoesNotCountAKilledWordAsMeasured()
    {
        var manifest = await Publish(
            new TrialReviewObservation("case", "word", "analysed", Evidence()),
            new TrialReviewObservation("case", "word", "killed", Evidence()));

        Assert.Equal(1, manifest.Summary.Summary.Incomplete.After.NotMeasured);
        Assert.Equal(0, manifest.Summary.Summary.Incomplete.Before.NotMeasured);
        Assert.False(manifest.Provenance!.ComparisonComplete);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task ALowercaseSpellingIsCompleteOnlyWhenTheSameEvidenceWouldCompleteAWord(bool unavailable, int finished)
    {
        var lower = Evidence(unavailable: unavailable ? ["projection"] : []) with { Word = "word" };
        var written = Evidence() with { Word = "Word" };
        var manifest = await Publish(
            new TrialReviewObservation("case", "Word", "analysed", written) { ExpandedForms = [lower] },
            new TrialReviewObservation("case", "Word", "analysed", written) { ExpandedForms = [lower] });

        Assert.Equal(2, manifest.Provenance!.ExpandedCount);
        Assert.Equal(finished, manifest.Provenance.FinishedCount);
    }

    [Fact]
    public async Task IdenticalCircumfixProjectionFailureWithShiftedOrdinalsDoesNotUnmeasureTrialGate()
    {
        var before = new TrialReviewObservation("case", "word", "analysed",
            Evidence(unavailable: ["circumfix allomorph ordinal 12 is missing occurrence 1"]));
        var after = new TrialReviewObservation("case", "word", "analysed",
            Evidence(unavailable: ["circumfix allomorph ordinal 10 is missing occurrence 1"]));

        var manifest = await Publish(before, after);
        var gate = manifest.Summary.Gate!;

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Empty(gate.StoppedWords);
    }

    [Fact]
    public async Task IdenticalCircumfixProjectionFailureInDeclaredGateSetDoesNotUnmeasureTrialGate()
    {
        var before = new TrialReviewObservation("case", "word", "analysed",
            Evidence(unavailable: ["circumfix allomorph ordinal 12 is missing occurrence 1"]));
        var after = new TrialReviewObservation("case", "word", "analysed",
            Evidence(unavailable: ["circumfix allomorph ordinal 10 is missing occurrence 1"]));
        var sets = new[] { new ReviewSetBinding("gold", "gold", "regression", "m", "e", "s", []) };
        var memberships = new[] { new ReviewMembership("gold", "case", "regression", 1, null, null, []) };
        var declaration = new TrialGateDeclaration("p", "scope", [new TrialGateSet("gold", "s", "m", "e")]);

        var manifest = await Publish(before, after, sets, memberships, declaration);
        var gate = manifest.Summary.Gate!;

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Empty(gate.StoppedWords);
    }

    [Fact]
    public async Task NewCircumfixProjectionFailureStillUnmeasuresTrialGate()
    {
        var before = new TrialReviewObservation("case", "word", "analysed", Evidence());
        var after = new TrialReviewObservation("case", "word", "analysed",
            Evidence(unavailable: ["circumfix allomorph ordinal 10 is missing occurrence 1"]));

        var manifest = await Publish(before, after);
        var gate = manifest.Summary.Gate!;

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Equal(["word"], gate.StoppedWords);
    }

    [Fact]
    public async Task CircumfixProjectionFailureFollowedByRealParseStopStillUnmeasuresTrialGate()
    {
        var before = new TrialReviewObservation("case", "word", "analysed",
            Evidence(unavailable: ["circumfix allomorph ordinal 12 is missing occurrence 1"]));
        var after = new TrialReviewObservation("case", "word", "capped", Evidence(capped: true));

        var manifest = await Publish(before, after);
        var gate = manifest.Summary.Gate!;

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Equal(["word"], gate.StoppedWords);
    }

    private async Task<StoredReviewReport> Publish(
        TrialReviewObservation before,
        TrialReviewObservation after,
        IReadOnlyList<ReviewSetBinding>? sets = null,
        IReadOnlyList<ReviewMembership>? memberships = null,
        TrialGateDeclaration? declaredGate = null)
    {
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null,
            sets ?? [], [], [Planned with { Word = before.Word, Memberships = memberships ?? [] }])
        {
            DeclaredGate = declaredGate,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = new BaselineToken("project", "sha256:" + new string('a', 64), "1",
                "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
            BeforeExpansionForms = before.ExpandedForms?.ToDictionary(_ => "case", form => form.Word),
        });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(),
            proposalId = _proposal.Value, operations = Array.Empty<object>() });
        new JobRepository(_database).Create("trial", "project", TrialJobHandler.TrialKind,
            JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: reference), MotifJson.CreateOptions()),
            "2026-01-01T00:00:00Z");
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', " +
                "TrialProposalId=$p, ResultJson='{}' WHERE JobId='trial';";
            command.Parameters.AddWithValue("$p", _proposal.Value);
            command.ExecuteNonQuery();
        }
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest("trial"),
            new TrialReviewLedger("trial", reference, [before], [after], []));
        return new ReviewReportRepository(_database).ReadManifest(id)!;
    }
}
