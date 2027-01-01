using System.Collections.Immutable;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialSplitListedWordsTests
{
    private static string Id(int kind, int n) => CanonicalId.FromGuid(new Guid(kind, 0, 0, BitConverter.GetBytes((long)n + 1))).Value;

    private static string Native(string id) => CanonicalId.TryParse(id, out var parsed, out _)
        ? parsed.ToGuid().ToString("D") : throw new InvalidOperationException(id);

    private static ReadingMorpheme Morpheme(int entry, int sense, int allomorph) =>
        new(Id(10, entry), Id(11, sense), [], ReadingSenseStatus.Resolved, Id(12, entry), Id(13, allomorph), null, true, null, []);

    private static ParseAnalysis Reading(int entry, int sense, int allomorph = 0, string? splitOfListedEntry = null)
    {
        var morph = Morpheme(entry, sense, (entry * 100) + allomorph);
        return new([new ParseMorph(Native(morph.AllomorphId!), Native(morph.MsaId!), null, null)])
        {
            Signature = new ReadingSignature([morph]),
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
            SplitOfListedEntry = splitOfListedEntry,
        };
    }

    private static ReadingRow Row(ReadingSignature sig, Side side, string? splitOfListedEntry = null) =>
        new(sig.Id, side, IdentityState.Exact,
            [.. sig.Morphemes.Select(m => new Morph(m.AllomorphId, m.MsaId, [], "", ""))],
            true, [], [])
        { Signature = sig, SplitOfListedEntry = splitOfListedEntry };

    [Fact]
    public void SplitOfListedEntryStaysOutOfEqualityKeysAndDoesNotLookNew()
    {
        var whole = Reading(1, 1);
        var marked = whole with { SplitOfListedEntry = Native(Id(10, 1)) };
        Assert.Equal(whole.Signature!.Id, marked.Signature!.Id);

        var delta = new ReviewCaseDelta("c/0", "k/0", "word", "ws", false, false, false, [], [], [], [])
        {
            Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
            After = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
            Readings = [Row(whole.Signature, Side.Before, null), Row(marked.Signature, Side.After, marked.SplitOfListedEntry)],
        };
        var verdict = WordTrialVerdict.Decide(delta, new WordRules(EntryMergeMap.Empty, null, new HashSet<string>()));
        Assert.Equal(SecondReading.None, verdict.SecondReading);
    }

    [Fact]
    public void MixedNewReadingsStayInOtherGroupWhileAllSplitNewReadingsAreGroupedApart()
    {
        var baseReading = Reading(1, 1).Signature!;
        var splitReading = Reading(2, 2).Signature!;
        var plainReading = Reading(3, 3).Signature!;
        var entryId = Native(Id(10, 99));

        ReviewCaseDelta Delta(string word, params ReadingRow[] rows) =>
            new(word, word, word, "ws", false, false, false, [], [], [], [])
            {
                Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
                After = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
                Readings = rows,
            };

        var rules = new WordRules(EntryMergeMap.Empty, null, new HashSet<string>());
        var onlySplit = WordTrialVerdict.Decide(Delta("split",
            Row(baseReading, Side.Before),
            Row(baseReading, Side.After),
            Row(splitReading, Side.After, entryId)), rules);
        var mixed = WordTrialVerdict.Decide(Delta("mixed",
            Row(baseReading, Side.Before),
            Row(baseReading, Side.After),
            Row(splitReading, Side.After, entryId),
            Row(plainReading, Side.After, null)), rules);
        var plain = WordTrialVerdict.Decide(Delta("plain",
            Row(baseReading, Side.Before),
            Row(baseReading, Side.After),
            Row(plainReading, Side.After, null)), rules);

        Assert.Equal(SecondReading.SplitListed, onlySplit.SecondReading);
        Assert.Equal(SecondReading.Doubled, mixed.SecondReading);
        Assert.Equal(SecondReading.Doubled, plain.SecondReading);
    }

    [Fact]
    public async Task ReportOrdersOtherSecondReadingsFirstAndDeclaringSplitListedWithReasonSettlesOnlyThatGroup()
    {
        var root = MachineScope.UniqueScratch("motif-split-listed-");
        Directory.CreateDirectory(root);
        try
        {
            var fwdata = Path.Combine(root, "project.fwdata");
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
                new ProjectLocator(fwdata, "project"), MotifSchema.CurrentSchema, new Version(1, 0));
            var proposal = CanonicalId.Mint("proposal/").Value;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
                command.Parameters.AddWithValue("$id", proposal);
                command.ExecuteNonQuery();
            }
            var entryId = Native(Id(10, 99));
            var words = new[] { "plain", "split1", "split2", "unchanged" };
            var planned = words.Select((w, i) => new ReviewPlannedCase($"c/{i}", $"k/{i}", w, "ws", null, [], [])).ToList();
            var inputs = new FrozenReviewInputs("project", proposal, "scope", "manifest", null, [], [], planned);
            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
            var reference = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
            var proposalJson = JsonSerializer.Serialize(new
            { contractVersions = new Dictionary<string, string>(), proposalId = proposal, operations = Array.Empty<object>() });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference);
            new JobRepository(database).RecordInterrupted("job/split", "project", "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "{\"assessmentIds\":[\"assessment/after\"]}",
                "2026-01-01T00:00:00Z", JobStatus.Failed);

            var r1 = Reading(1, 1);
            var r2 = Reading(2, 2);
            var r3 = Reading(3, 3, splitOfListedEntry: entryId);
            TrialReviewObservation Obs(int i, ParseAnalysis[] readings) =>
                new($"c/{i}", words[i], "analysed",
                    new ParseWordEvidence(ParseMorphEvidence.Schema, 0, words[i], 0, false, false, false, readings, [])
                    { SchemaVersion = ParseMorphEvidence.SchemaVersion });

            var before = new[] { Obs(0, [r1]), Obs(1, [r1]), Obs(2, [r1]), Obs(3, [r1]) };
            var after = new[]
            {
                Obs(0, [r1, r2]),
                Obs(1, [r1, r3]),
                Obs(2, [r1, r3]),
                Obs(3, [r1 with { SplitOfListedEntry = entryId }]),
            };
            var ledger = new TrialReviewLedger("job/split", reference, before, after, []);
            var publisher = new TrialReviewPublisher(database);
            var firstId = await publisher.PublishAsync(new ReviewPublishRequest("job/split"), ledger, CancellationToken.None);
            var reports = new ReviewReportRepository(database);
            var first = reports.ReadManifest(firstId)!.Summary;

            Assert.Equal(["plain"], first.DoubledWords);
            Assert.Equal(["split1", "split2"], first.SplitListedWords);
            Assert.Null(first.ExpectedSplitListedReason);
            Assert.Equal(TrialGateState.Unmeasured, first.Gate!.State);
            Assert.Equal([TrialHoldKind.DoubledWords, TrialHoldKind.SplitListedWords],
                first.Gate.Holds!.Select(h => h.Kind).ToArray());
            var kinds = first.ChangeFacts!.Kinds.Select(k => k.Kind).ToArray();
            Assert.Equal([TrialChangeKind.SecondReadingAdded, TrialChangeKind.SecondReadingSplitsListedWord], kinds);
            Assert.Contains("splits a listed word", first.Gate.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain("harmless", first.Gate.Reason, StringComparison.OrdinalIgnoreCase);

            // Verify ReadingRow carries splitOfListedEntry for queryability.
            var splitRead = new TrialReviewCommands(database).Read(
                new ReviewReadRequest("project", proposal, ReportId: firstId.Value, Word: "split1", Side: Side.After));
            Assert.True(splitRead.Succeeded, splitRead.Refusal?.Message);
            var splitWord = Assert.IsType<AvailableTrialResult>(splitRead.Value).Report.Word!;
            Assert.Contains(splitWord.Readings.Items.OfType<ReadingRow>(), row => row.SplitOfListedEntry == entryId);

            // Trial page lists other second readings first even when split has more words.
            var emptyAlerts = new AlertRead(new ReadingAlertTable.Result(new ReadingAlerts(
                new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01), []),
                new Dictionary<string, string>()), null);
            var page = TrialPage.Of(fwdata, new AvailableTrialResult(first with { Freshness = new Freshness(FreshnessRelation.Current, []) }), emptyAlerts,
                new ApplyVerdict.Answer(new Refusal(RefusalCodes.ApplyTrialGate, FailureReason.Refused, first.Gate.Reason!)),
                TestActors.Person)!;
            var asks = page["decisions"]!.AsArray().Select(d => (string)d!["ask"]!).ToArray();
            Assert.Equal(2, asks.Length);
            Assert.Contains("second reading", asks[0], StringComparison.Ordinal);
            Assert.Contains("splits a listed word", asks[1], StringComparison.Ordinal);
            Assert.DoesNotContain("harmless", asks[1], StringComparison.OrdinalIgnoreCase);
            var changeLines = page["changes"]!.AsArray().Select(c => (string)c!).ToArray();
            Assert.Equal(2, changeLines.Length);
            Assert.Contains("gains another reading", changeLines[0], StringComparison.Ordinal);
            Assert.Contains("splits a listed word", changeLines[1], StringComparison.Ordinal);

            // Declaring split-listed settles that group while keeping words visible and plain held.
            var secondId = await publisher.PublishAsync(new ReviewPublishRequest("job/split",
                DeclaredBy: "person:tester", ExpectedSplitListed: "compounds intentionally split"), ledger, CancellationToken.None);
            var second = reports.ReadManifest(secondId)!.Summary;
            Assert.Equal(["plain"], second.DoubledWords);
            Assert.Equal(["split1", "split2"], second.SplitListedWords);
            Assert.Equal("compounds intentionally split", second.ExpectedSplitListedReason);
            Assert.Null(second.UnusedSplitListedReason);
            Assert.Equal([TrialHoldKind.DoubledWords], second.Gate!.Holds!.Select(h => h.Kind).ToArray());

            // Declaring plain turns the gate green while keeping split-listed words visible and waived.
            var thirdId = await publisher.PublishAsync(new ReviewPublishRequest("job/split",
                ExpectedGoldDoubled: ["plain\tintended"], DeclaredBy: "person:tester",
                ExpectedSplitListed: "compounds intentionally split"), ledger, CancellationToken.None);
            var third = reports.ReadManifest(thirdId)!.Summary;
            Assert.Equal(TrialGateState.Green, third.Gate!.State);
            Assert.Equal(["split1", "split2"], third.SplitListedWords);
            Assert.Equal("compounds intentionally split", third.ExpectedSplitListedReason);
            var waiver = AutonomousTrialGate.WaiverOf(third, third.Gate);
            Assert.Equal("compounds intentionally split", waiver.ExpectedSplitListed);
            var echo = AutonomousTrialGate.EchoOf(waiver)!;
            Assert.Equal("compounds intentionally split", echo.ExpectedSplitListed);
            Assert.Equal(waiver.DeclaredSetsDigest, echo.Digest);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void BlankOrMissingSplitListedReasonRefusesCleanly()
    {
        Assert.NotNull(TrialGateEvaluation.WorkReasonProblem("", "--expect-split-listed"));
        Assert.NotNull(TrialGateEvaluation.WorkReasonProblem("   ", "--expect-split-listed"));
        Assert.Null(TrialGateEvaluation.WorkReasonProblem("compounds verified", "--expect-split-listed"));
        var refusal = ProposalTrialReads.Validate(
            new ProposalTrialRequest("p.fwdata", "prop", RefreshReport: true, ExpectSplitListed: "   "),
            TestActors.Person);
        Assert.NotNull(refusal);
        Assert.Equal(RefusalCodes.TrialCheckInvalid, refusal!.Code);
        Assert.Contains("--expect-split-listed", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnusedSplitListedReasonIsRecordedAndDoesNotHold()
    {
        var root = MachineScope.UniqueScratch("motif-split-unused-");
        Directory.CreateDirectory(root);
        try
        {
            var fwdata = Path.Combine(root, "project.fwdata");
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
                new ProjectLocator(fwdata, "project"), MotifSchema.CurrentSchema, new Version(1, 0));
            var proposal = CanonicalId.Mint("proposal/").Value;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
                command.Parameters.AddWithValue("$id", proposal);
                command.ExecuteNonQuery();
            }
            var planned = new List<ReviewPlannedCase> { new("c/0", "k/0", "same", "ws", null, [], []) };
            var inputs = new FrozenReviewInputs("project", proposal, "scope", "manifest", null, [], [], planned);
            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
            var reference = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
            var proposalJson = JsonSerializer.Serialize(new
            { contractVersions = new Dictionary<string, string>(), proposalId = proposal, operations = Array.Empty<object>() });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference);
            new JobRepository(database).RecordInterrupted("job/unused", "project", "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "{\"assessmentIds\":[\"assessment/after\"]}",
                "2026-01-01T00:00:00Z", JobStatus.Failed);
            var r1 = Reading(1, 1);
            var obs = new TrialReviewObservation("c/0", "same", "analysed",
                new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "same", 0, false, false, false, [r1], [])
                { SchemaVersion = ParseMorphEvidence.SchemaVersion });
            var ledger = new TrialReviewLedger("job/unused", reference, [obs], [obs], []);
            var id = await new TrialReviewPublisher(database).PublishAsync(
                new ReviewPublishRequest("job/unused", DeclaredBy: "person:tester", ExpectedSplitListed: "not needed"),
                ledger, CancellationToken.None);
            var report = new ReviewReportRepository(database).ReadManifest(id)!.Summary;
            Assert.Null(report.SplitListedWords);
            Assert.Null(report.ExpectedSplitListedReason);
            Assert.Equal("not needed", report.UnusedSplitListedReason);
            Assert.Equal(TrialGateState.Green, report.Gate!.State);
        }
        finally { Directory.Delete(root, true); }
    }
}
