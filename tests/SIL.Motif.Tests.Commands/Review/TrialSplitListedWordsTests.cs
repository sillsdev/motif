using System.Collections.Immutable;
using System.Text.Json;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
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
using SIL.Motif.Host.Assess;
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
            Assert.DoesNotContain("A new file replaces", asks[1], StringComparison.Ordinal);
            var changeLines = page["changes"]!.AsArray().Select(c => (string)c!).ToArray();
            Assert.Equal(2, changeLines.Length);
            Assert.Contains("gains another reading", changeLines[0], StringComparison.Ordinal);
            Assert.Contains("splits a listed word", changeLines[1], StringComparison.Ordinal);

            // TrialReviewTextRenderer prints other second readings before splits-a-listed-word.
            var rendered = TrialReviewTextRenderer.Render(new AvailableTrialResult(first));
            var plainIdx = rendered.IndexOf("New double readings outside the approved words", StringComparison.Ordinal);
            var splitIdx = rendered.IndexOf("New second readings that split a listed word (holding, 2)", StringComparison.Ordinal);
            Assert.True(plainIdx >= 0 && splitIdx > plainIdx, rendered);
            Assert.DoesNotContain("harmless", rendered, StringComparison.OrdinalIgnoreCase);

            // Declaring split-listed settles that group while keeping words visible and plain held.
            var secondId = await publisher.PublishAsync(new ReviewPublishRequest("job/split",
                DeclaredBy: "person:tester", ExpectedSplitListed: "compounds intentionally split"), ledger, CancellationToken.None);
            var second = reports.ReadManifest(secondId)!.Summary;
            Assert.Equal(["plain"], second.DoubledWords);
            Assert.Equal(["split1", "split2"], second.SplitListedWords);
            Assert.Equal("compounds intentionally split", second.ExpectedSplitListedReason);
            Assert.Null(second.UnusedSplitListedReason);
            Assert.Equal([TrialHoldKind.DoubledWords], second.Gate!.Holds!.Select(h => h.Kind).ToArray());

            var renderedSecond = TrialReviewTextRenderer.Render(new AvailableTrialResult(second));
            Assert.Contains("New second readings that split a listed word (declared, 2)", renderedSecond, StringComparison.Ordinal);
            Assert.Contains("compounds intentionally split", renderedSecond, StringComparison.Ordinal);

            var pageSecond = TrialPage.Of(fwdata,
                new AvailableTrialResult(second with { Freshness = new Freshness(FreshnessRelation.Current, []) }),
                emptyAlerts,
                new ApplyVerdict.Answer(new Refusal(RefusalCodes.ApplyTrialGate, FailureReason.Refused, second.Gate.Reason!)),
                TestActors.Person)!;
            var asksSecond = pageSecond["decisions"]!.AsArray().Select(d => (string)d!["ask"]!).ToArray();
            Assert.Single(asksSecond);
            Assert.DoesNotContain("splits a listed word", asksSecond[0], StringComparison.Ordinal);
            Assert.Contains(pageSecond["changes"]!.AsArray().Select(c => (string)c!), line => line.Contains("splits a listed word", StringComparison.Ordinal));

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

    [Fact]
    public void CheckCommandCompareReportsSplitListedSecondReadings()
    {
        var entryId = Native(Id(10, 99));
        var r1 = Reading(1, 1);
        var rSplit = Reading(2, 2, splitOfListedEntry: entryId);
        var beforeEv = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "comp", 0, false, false, false, [r1], [])
        { SchemaVersion = ParseMorphEvidence.SchemaVersion };
        var afterEv = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "comp", 0, false, false, false, [r1, rSplit], [])
        { SchemaVersion = ParseMorphEvidence.SchemaVersion };

        var before = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["comp"] = new([new CheckCommand.Reading(r1.Signature!.Id, "r1", "", r1)], null, 1) { Evidence = beforeEv },
        };
        var after = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["comp"] = new([new CheckCommand.Reading(r1.Signature!.Id, "r1", "", r1),
                new CheckCommand.Reading(rSplit.Signature!.Id, "rSplit", "", rSplit)], null, 1) { Evidence = afterEv },
        };

        var cases = new[] { new ReviewPlannedCase("c/0", "comp", "comp", "ws", null, [], []) };
        var response = CheckCommand.Compare(["comp"], [], LowercasePass.ForTag("en"), before, after, cases);
        Assert.NotNull(response.Hold);
        Assert.Contains("splits a listed word", response.Hold, StringComparison.Ordinal);
        Assert.Contains("--expect-split-listed", response.Hold, StringComparison.Ordinal);
        Assert.Contains(response.Doubled.Rows, row => row.Word == "comp");
    }

    [Fact]
    public void SenseWideningPreExistingSplitAndWhitespaceMarksFailClosed()
    {
        var entryId = Native(Id(10, 99));
        var m1 = new ReadingMorpheme(Id(10, 1), Id(11, 1), [], ReadingSenseStatus.Resolved, Id(12, 1), Id(13, 100), null, true, null, []);
        var m1Widened = new ReadingMorpheme(Id(10, 1), null, [Id(11, 1), Id(11, 2)], ReadingSenseStatus.Ambiguous, Id(12, 1), Id(13, 100), null, true, null, []);
        var baseSig = new ReadingSignature([m1]);
        var widenedSig = new ReadingSignature([m1Widened]);
        var splitSig = Reading(2, 2).Signature!;
        var plainSig = Reading(3, 3).Signature!;
        var rules = new WordRules(EntryMergeMap.Empty, null, new HashSet<string>());

        ReviewCaseDelta Delta(string word, params ReadingRow[] rows) =>
            new(word, word, word, "ws", false, false, false, [], [], [], [])
            {
                Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
                After = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
                Readings = rows,
            };

        // Sense-widened unmarked new signature alongside a split-listed reading must stay in Doubled.
        var senseMixed = WordTrialVerdict.Decide(Delta("sensemixed",
            Row(baseSig, Side.Before),
            Row(widenedSig, Side.After, null),
            Row(splitSig, Side.After, entryId)), rules);
        Assert.Equal(SecondReading.Doubled, senseMixed.SecondReading);

        // Pre-existing split-listed reading plus a new unmarked reading must stay in Doubled.
        var preSplit = WordTrialVerdict.Decide(Delta("presplit",
            Row(baseSig, Side.Before, entryId),
            Row(baseSig, Side.After, entryId),
            Row(plainSig, Side.After, null)), rules);
        Assert.Equal(SecondReading.Doubled, preSplit.SecondReading);

        // Empty or whitespace splitOfListedEntry marks must be treated as unmarked.
        var emptyMark = WordTrialVerdict.Decide(Delta("emptymark",
            Row(baseSig, Side.Before),
            Row(baseSig, Side.After),
            Row(splitSig, Side.After, "")), rules);
        var wsMark = WordTrialVerdict.Decide(Delta("wsmark",
            Row(baseSig, Side.Before),
            Row(baseSig, Side.After),
            Row(splitSig, Side.After, "   ")), rules);
        Assert.Equal(SecondReading.Doubled, emptyMark.SecondReading);
        Assert.Equal(SecondReading.Doubled, wsMark.SecondReading);

        // TrialChangeCounter also treats whitespace mark as SecondReadingAdded.
        var counter = new TrialChangeCounter(null, EntryMergeMap.Empty);
        var rBase = Reading(1, 1);
        var rWs = Reading(2, 2, splitOfListedEntry: "   ");
        counter.Add(Delta("wsmark"),
            new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "wsmark", 0, false, false, false, [rBase], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion },
            new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "wsmark", 0, false, false, false, [rBase, rWs], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion });
        Assert.Equal([TrialChangeKind.SecondReadingAdded], counter.Facts([], []).Kinds.Select(k => k.Kind).ToArray());

        // Blank or whitespace ExpectedSplitListedReason still holds SplitListedWords.
        var report = new ReportView("motif.proposal-review-report", 1, "r1", "d1", DetailLevel.Summary,
            new ReportPins("p", "prop", null, "intent", null, [], "j",
                new BaselineToken("p", "sha256:" + new string('a', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                new CandidatePin("c", null, null), null, [], 0, null, null, new WarningCheckPins(null, null), [], "m", "review-v11"),
            new Freshness(FreshnessRelation.Current, []),
            new ReviewSummary("No red flags means only 'not bad', never 'good'.", [],
                new IncompleteSummary("Incomplete", 0, 0, new IncompleteSide(0, 0, []), new IncompleteSide(0, 0, []), [], 0),
                new WordformSummary(1, new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), 0, 0),
                new ApprovedSummary(0, 0, 0, 0, 0),
                new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
                new CoverageSummary(0, new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []), null),
                [], new NegativeSummary(0, 0, 0, 0), new ParserWorkChange(),
                new WarningSummary(0, 0, 0), [], new EffectsSummary(null, false), []),
            [.. Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Complete, [], 0))],
            [], DetailAvailability.Available, [], null, null, null, [])
        {
            SplitListedWords = ["comp"],
            ExpectedSplitListedReason = "   ",
        };
        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(report), [], new TrialGateEvaluation.GateWords([], []));
        Assert.Contains(gate.Holds!, h => h.Kind == TrialHoldKind.SplitListedWords);
    }

    [Fact]
    public void MultiCaseWordWithOneUnmarkedCaseAcrossNfcAndNfdStaysInDoubled()
    {
        var entryId = Native(Id(10, 99));
        var r1 = Reading(1, 1).Signature!;
        var rSplit = Reading(2, 2).Signature!;
        var rPlain = Reading(3, 3).Signature!;
        var nfc = "caf\u00e9";
        var nfd = "cafe\u0301";
        ReviewCaseDelta Delta(string key, string word, params ReadingRow[] rows) =>
            new(key, word, word, "ws", false, false, false, [], [], [], [])
            {
                Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
                After = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
                Readings = rows,
            };

        var evidence = new TrialGateEvidence();
        evidence.Add(Delta("c/0", nfc, Row(r1, Side.Before), Row(r1, Side.After), Row(rSplit, Side.After, entryId)), null);
        evidence.Add(Delta("c/1", nfd, Row(r1, Side.Before), Row(r1, Side.After), Row(rPlain, Side.After, null)), null);

        Assert.Single(evidence.DoubledWords);
        Assert.Empty(evidence.SplitListedWords);
    }

    [Fact]
    public async Task FastRefreshPreservesSplitListedWordsAndAppliesExpectedSplitListed()
    {
        var root = MachineScope.UniqueScratch("motif-split-fast-");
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
            var r1 = Reading(1, 1);
            var rSplit = Reading(2, 2, splitOfListedEntry: entryId);
            var planned = new List<ReviewPlannedCase> { new("c/0", "k/0", "comp", "ws", null, [], []) };
            var inputs = new FrozenReviewInputs("project", proposal, "scope", "manifest", null, [], [], planned);
            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
            var reference = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
            var beforeEv = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "comp", 0, false, false, false, [r1], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };
            var afterEv = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "comp", 0, false, false, false, [r1, rSplit], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };
            var beforeAssessment = "assessment/" + Guid.NewGuid().ToString("N");
            var afterAssessment = "assessment/" + Guid.NewGuid().ToString("N");
            var repo = new AssessmentRepository(database);
            repo.Record(new NewAssessmentRecord(beforeAssessment, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("scope", ["comp"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([new AssessedWord("comp", "analysed", []) { Morphology = beforeEv }], null)));
            repo.Record(new NewAssessmentRecord(afterAssessment, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("scope", ["comp"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([new AssessedWord("comp", "analysed", []) { Morphology = afterEv }], null)));
            var proposalJson = JsonSerializer.Serialize(new
            { contractVersions = new Dictionary<string, string>(), proposalId = proposal, operations = Array.Empty<object>() });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                ReviewBaselines = [new ReviewBaselinePartition("ws", ["c/0"], [beforeAssessment])],
            };
            new JobRepository(database).RecordInterrupted("job/fast-split", "project", "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
                JsonSerializer.Serialize(new
                {
                    assessmentIds = new[] { afterAssessment },
                    reviewAfter = new[] { new ReviewAfterPartition("ws", ["c/0"], [afterAssessment]) },
                }, MotifJson.CreateOptions()),
                "2026-01-01T00:00:00Z", JobStatus.Failed);

            var publisher = new TrialReviewPublisher(database);
            var firstId = await publisher.PublishAsync(new ReviewPublishRequest("job/fast-split"), CancellationToken.None);
            var reports = new ReviewReportRepository(database);
            var first = reports.ReadManifest(firstId)!.Summary;
            Assert.Equal(["comp"], first.SplitListedWords);
            Assert.Contains(first.Gate!.Holds!, h => h.Kind == TrialHoldKind.SplitListedWords);

            // Fast refresh (ledger: null) against the saved review-v11 delta-indexed report.
            var secondId = await publisher.PublishAsync(new ReviewPublishRequest("job/fast-split",
                DeclaredBy: "person:tester", ExpectedSplitListed: "fast-refresh accepted"), CancellationToken.None);
            var second = reports.ReadManifest(secondId)!.Summary;
            Assert.Equal(["comp"], second.SplitListedWords);
            Assert.Equal("fast-refresh accepted", second.ExpectedSplitListedReason);
            Assert.Equal(TrialGateState.Green, second.Gate!.State);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void TrialJobInputRoundTripsExpectedSplitListed()
    {
        var input = new TrialJobInput(null, null) { ExpectedSplitListed = "compounds checked" };
        var json = JsonSerializer.Serialize(input, MotifJson.CreateOptions());
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("compounds checked", doc.RootElement.GetProperty("expectedSplitListed").GetString());
        var back = TrialJobInput.Parse(json);
        Assert.Equal("compounds checked", back.ExpectedSplitListed);
    }
}
