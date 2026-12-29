using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialFastCheckParityTests(ITestOutputHelper output)
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();

    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ReadingSignature Sig(int number, bool stem = true) => new([new ReadingMorpheme(Id(number), Id(900001), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, stem, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    private static ParseAnalysis AnalysisOf(ReadingSignature signature, ReadingAcceptance acceptance = ReadingAcceptance.LexiconBacked)
    {
        var morphs = signature.Morphemes.Select(m => new ParseMorph(
            CanonicalId.Parse(m.AllomorphId!).ToGuid().ToString("D"),
            CanonicalId.Parse(m.MsaId!).ToGuid().ToString("D"),
            m.InflectionTypeId is null ? null : CanonicalId.Parse(m.InflectionTypeId).ToGuid().ToString("D"),
            null)).ToArray();
        return new ParseAnalysis(morphs)
        {
            Signature = signature,
            MorphemeAcceptance = Enumerable.Repeat(acceptance, morphs.Length).ToArray(),
        };
    }

    private static ParseAnalysis GuessedAnalysis(string guessed = "unk") =>
        new([new ParseMorph(null, null, null, guessed)])
        {
            MorphemeAcceptance = [ReadingAcceptance.Guessed],
        };

    private static AssessedWord Word(string word, string outcome, ParseAnalysis[] analyses,
        int? elapsedMs = 10, long? parserWork = 50, bool invalidShape = false, bool capped = false, bool timedOut = false,
        int evidenceElapsedMs = 0, string? lowercaseOf = null, bool screened = false) =>
        new(word, outcome, [], elapsedMs)
        {
            ParserWork = parserWork,
            LowercaseOf = lowercaseOf,
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, evidenceElapsedMs, capped, timedOut,
                invalidShape, analyses, []) { SchemaVersion = ParseMorphEvidence.SchemaVersion, Screened = screened },
        };

    private static ProposalCompareExports.FormSpec RowSpec(string word, AssessedWord? before, AssessedWord? after,
        string? ws = "ws") =>
        new(word, [], [], ws) { Rows = (before, after) };

    private static void DeclareGate(string project, params (string Id, string Role, string[] Words)[] sets)
    {
        var located = new SIL.Motif.Contract.Projects.ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        var directory = Path.GetDirectoryName(project)!;
        var toml = new System.Text.StringBuilder("[gate]\nword-sets = [" + string.Join(", ", sets.Select(set => $"\"{set.Id}\"")) + "]\n");
        foreach (var (id, role, words) in sets)
        {
            toml.Append($"[[review-word-set]]\nid = \"{id}\"\nname = \"{id}\"\nrole = \"{role}\"\nmanifest = \"{id}.jsonl\"\n");
            File.WriteAllLines(Path.Combine(directory, id + ".jsonl"), new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }
                .Concat(words.Select((word, index) => "{\"caseId\":\"" + id + index + "\",\"word\":\"" + word +
                    "\",\"writingSystemId\":\"ws\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}")));
        }
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(located), toml.ToString());
    }

    private static string Publish(string project, IReadOnlyList<ProposalCompareExports.FormSpec> forms,
        IReadOnlyList<string>? expectedGoldDoubled = null,
        IReadOnlyList<string>? expectedLosses = null,
        Func<FrozenReviewInputs, FrozenReviewInputs>? freeze = null)
    {
        var id = "";
        var outcome = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms,
                expectedGoldDoubled: expectedGoldDoubled, expectedLosses: expectedLosses, freeze: freeze);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return id;
    }

    private static ReadingSignature MultiMorphSig(int number) => new([
        new ReadingMorpheme(Id(number + 10000), Id(900101), [], ReadingSenseStatus.Resolved, Id(number + 10100), Id(number + 10200), null, false, null, []),
        new ReadingMorpheme(Id(number), Id(900001), [], ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, true, null,
            [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])]),
        new ReadingMorpheme(Id(number + 20000), Id(900201), [], ReadingSenseStatus.Resolved, Id(number + 20100), Id(number + 20200), null, false, null, []),
    ]);

    private static (CommandOutcome<ReadingDelta> Check, RepositoryReadCount Reads)
        RunCheckOnly(string project, string jobId, TrialExpectations expectations, bool forceFullDecode)
    {
        var previous = TrialReadingDelta.ForceFullDecodeForTests.Value;
        TrialReadingDelta.ForceFullDecodeForTests.Value = forceFullDecode;
        try
        {
            using var scope = RepositoryReadCounters.BeginScope();
            var check = TrialReadingDelta.Check(new ReadTrialDeltaRequest(project, JobId: jobId, Classes: [.. ReadingDeltaClasses.All]),
                expectations, TestActors.Person);
            return (check, scope.Snapshot());
        }
        finally
        {
            TrialReadingDelta.ForceFullDecodeForTests.Value = previous;
        }
    }

    private static (CommandOutcome<ReadingDelta> Check, CommandOutcome<AlertRead> Alerts, RepositoryReadCount Reads)
        RunCheck(string project, string proposalId, TrialExpectations expectations, bool forceFullDecode)
    {
        var previous = TrialReadingDelta.ForceFullDecodeForTests.Value;
        TrialReadingDelta.ForceFullDecodeForTests.Value = forceFullDecode;
        try
        {
            var jobId = "";
            var find = ProjectStoreCommand.ReadExisting(project, CommandOutcome<string>.Success(""), (database, located) =>
                CommandOutcome<string>.Success(Trials.JobsFor(database, located, CanonicalId.Parse(proposalId)).First().JobId));
            jobId = find.Value!;

            using var scope = RepositoryReadCounters.BeginScope();
            var check = TrialReadingDelta.Check(new ReadTrialDeltaRequest(project, JobId: jobId, Classes: [.. ReadingDeltaClasses.All]),
                expectations, TestActors.Person);
            var alerts = TrialReadingDelta.ReadAlerts(project, jobId);
            return (check, alerts, scope.Snapshot());
        }
        finally
        {
            TrialReadingDelta.ForceFullDecodeForTests.Value = previous;
        }
    }

    private static void AssertParity(
        (CommandOutcome<ReadingDelta> Check, CommandOutcome<AlertRead> Alerts, RepositoryReadCount Reads) fast,
        (CommandOutcome<ReadingDelta> Check, CommandOutcome<AlertRead> Alerts, RepositoryReadCount Reads) full)
    {
        Assert.Equal(full.Check.Succeeded, fast.Check.Succeeded);
        Assert.Equal(full.Check.Refusal?.Code, fast.Check.Refusal?.Code);
        var fastJson = JsonSerializer.Serialize(fast.Check.Value, ReviewJson.Options);
        var fullJson = JsonSerializer.Serialize(full.Check.Value, ReviewJson.Options);
        Assert.Equal(fullJson, fastJson);

        Assert.Equal(full.Alerts.Succeeded, fast.Alerts.Succeeded);
        var fastAlerts = JsonSerializer.Serialize(fast.Alerts.Value?.Result, ReviewJson.Options);
        var fullAlerts = JsonSerializer.Serialize(full.Alerts.Value?.Result, ReviewJson.Options);
        Assert.Equal(fullAlerts, fastAlerts);
    }

    [Fact]
    public void FastPathMatchesFullDecodeAcrossAllWordClassesAndExpectations()
    {
        using var fixture = new SqliteProjectFixture();
        DeclareGate(fixture.Project,
            ("gold", "gold", ["gold-same", "gold-doubled", "gold-declared"]),
            ("neg", "negative", ["neg-same", "neg-rejected", "neg-lower"]),
            ("ctrl", "control", ["ctrl-same"]));

        var forms = new List<ProposalCompareExports.FormSpec>
        {
            RowSpec("same-zero", Word("same-zero", "no-analysis", []), Word("same-zero", "no-analysis", [])),
            RowSpec("same-one", Word("same-one", "analysed", [AnalysisOf(Sig(1))]), Word("same-one", "analysed", [AnalysisOf(Sig(1))])),
            RowSpec("same-two", Word("same-two", "analysed", [AnalysisOf(Sig(2)), AnalysisOf(Sig(3))]),
                Word("same-two", "analysed", [AnalysisOf(Sig(2)), AnalysisOf(Sig(3))])),
            RowSpec("same-guessed", Word("same-guessed", "analysed", [GuessedAnalysis()]),
                Word("same-guessed", "analysed", [GuessedAnalysis()])),
            RowSpec("same-mixed-guessed", Word("same-mixed-guessed", "analysed", [AnalysisOf(Sig(4)), GuessedAnalysis()]),
                Word("same-mixed-guessed", "analysed", [AnalysisOf(Sig(4)), GuessedAnalysis()])),
            // Timing-only diff: identical ending and readings, different ElapsedMs and ParserWork.
            RowSpec("timing-diff", Word("timing-diff", "analysed", [AnalysisOf(Sig(5))], elapsedMs: 12, parserWork: 40),
                Word("timing-diff", "analysed", [AnalysisOf(Sig(5))], elapsedMs: 99, parserWork: 120)),
            RowSpec("gained", Word("gained", "no-analysis", []), Word("gained", "analysed", [AnalysisOf(Sig(6))])),
            RowSpec("lost", Word("lost", "analysed", [AnalysisOf(Sig(7))]), Word("lost", "no-analysis", [])),
            RowSpec("changed", Word("changed", "analysed", [AnalysisOf(Sig(8))]), Word("changed", "analysed", [AnalysisOf(Sig(9))])),
            RowSpec("doubled-undeclared", Word("doubled-undeclared", "analysed", [AnalysisOf(Sig(10))]),
                Word("doubled-undeclared", "analysed", [AnalysisOf(Sig(10)), AnalysisOf(Sig(11))])),
            RowSpec("doubled-repeated", Word("doubled-repeated", "analysed", [AnalysisOf(Sig(12))]),
                Word("doubled-repeated", "analysed", [AnalysisOf(Sig(12)), AnalysisOf(Sig(12))])),
            RowSpec("gold-same", Word("gold-same", "analysed", [AnalysisOf(Sig(13))]), Word("gold-same", "analysed", [AnalysisOf(Sig(13))])),
            RowSpec("gold-doubled", Word("gold-doubled", "analysed", [AnalysisOf(Sig(14))]),
                Word("gold-doubled", "analysed", [AnalysisOf(Sig(14)), AnalysisOf(Sig(15))])),
            RowSpec("gold-declared", Word("gold-declared", "analysed", [AnalysisOf(Sig(16))]),
                Word("gold-declared", "analysed", [AnalysisOf(Sig(16)), AnalysisOf(Sig(17))])),
            RowSpec("neg-same", Word("neg-same", "no-analysis", []), Word("neg-same", "no-analysis", [])),
            RowSpec("neg-rejected", Word("neg-rejected", "analysed", [AnalysisOf(Sig(18))]), Word("neg-rejected", "no-analysis", [])),
            RowSpec("neg-lower", Word("neg-lower", "analysed", [AnalysisOf(Sig(19))], lowercaseOf: "Neg-Lower"),
                Word("neg-lower", "analysed", [AnalysisOf(Sig(19))], lowercaseOf: "Neg-Lower")),
            RowSpec("ctrl-same", Word("ctrl-same", "analysed", [AnalysisOf(Sig(20))]), Word("ctrl-same", "analysed", [AnalysisOf(Sig(20))])),
            RowSpec("stopped-after", Word("stopped-after", "analysed", [AnalysisOf(Sig(21))]),
                Word("stopped-after", "capped", [], capped: true)),
            RowSpec("timed-out-after", Word("timed-out-after", "analysed", [AnalysisOf(Sig(22))]),
                Word("timed-out-after", "timed-out", [], timedOut: true)),
            RowSpec("inv-rej-both", Word("inv-rej-both", "skipped", [], invalidShape: true),
                Word("inv-rej-both", "skipped", [], invalidShape: true)),
            RowSpec("inv-rej-after", Word("inv-rej-after", "analysed", [AnalysisOf(Sig(23))]),
                Word("inv-rej-after", "skipped", [], invalidShape: true)),
            RowSpec("inv-rej-after-empty", Word("inv-rej-after-empty", "no-analysis", []),
                Word("inv-rej-after-empty", "skipped", [], invalidShape: true)),
            RowSpec("inv-rej-before-empty", Word("inv-rej-before-empty", "skipped", [], invalidShape: true),
                Word("inv-rej-before-empty", "no-analysis", [])),
            RowSpec("unidentified-same",
                Word("unidentified-same", "analysed", [AnalysisOf(Sig(24), ReadingAcceptance.Unresolved)]),
                Word("unidentified-same", "analysed", [AnalysisOf(Sig(24), ReadingAcceptance.Unresolved)])),
            // Negative evidence ElapsedMs bypasses CanonicalizeMorphology, forcing Extra.Whole.
            RowSpec("whole-row",
                Word("whole-row", "analysed", [AnalysisOf(Sig(25))], evidenceElapsedMs: -1),
                Word("whole-row", "analysed", [AnalysisOf(Sig(25))], evidenceElapsedMs: -1)),
            RowSpec("whole-changed",
                Word("whole-changed", "analysed", [AnalysisOf(Sig(26))], evidenceElapsedMs: -1),
                Word("whole-changed", "analysed", [AnalysisOf(Sig(26)), AnalysisOf(Sig(27))], evidenceElapsedMs: -1)),
            // Duplicate NFC/NFD spellings where the NFD spelling (first in ordinal order) changed.
            RowSpec("a\u0301", Word("a\u0301", "analysed", [AnalysisOf(Sig(28))]),
                Word("a\u0301", "analysed", [AnalysisOf(Sig(29))])),
            RowSpec("\u00e1", Word("\u00e1", "analysed", [AnalysisOf(Sig(28))]),
                Word("\u00e1", "analysed", [AnalysisOf(Sig(28))])),
        };

        var proposal = Publish(fixture.Project, forms,
            expectedGoldDoubled: ["gold-declared\tdeclared competing parse"]);
        var expectations = new TrialExpectations(MaxDoubledFrac: 0.01);

        var fast = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: false);
        var full = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: true);

        AssertParity(fast, full);
        Assert.True(fast.Reads.RecordsDeserialized < full.Reads.RecordsDeserialized,
            $"Expected fast path ({fast.Reads.RecordsDeserialized}) to decode fewer words than full decode ({full.Reads.RecordsDeserialized}).");

        // Confirm Extra.Whole was genuinely stored (HasWhole == true) for whole-row and whole-changed.
        var verifyWhole = ProjectStoreCommand.ReadExisting(fixture.Project, CommandOutcome<string>.Success("no-store"), (database, located) =>
        {
            var repo = new AssessmentRepository(database);
            var job = Trials.JobsFor(database, located, CanonicalId.Parse(proposal)).First();
            var input = TrialJobInput.Parse(job.InputJson);
            var beforeId = input.ReviewBaselines!.First().AssessmentIds.First();
            var raw = repo.ReadRawRows(beforeId, new HashSet<string>(["whole-row", "whole-changed"], StringComparer.Ordinal));
            return CommandOutcome<string>.Success(raw["whole-row"].HasWhole && raw["whole-changed"].HasWhole ? "true" : "false");
        });
        Assert.Equal("true", verifyWhole.Value);

        output.WriteLine($"AllWordClasses deserialized: full={full.Reads.RecordsDeserialized}, fast={fast.Reads.RecordsDeserialized}");
    }

    [Fact]
    public void FastPathMatchesFullDecodeOnMultiWritingSystemSharedSpelling()
    {
        using var fixture = new SqliteProjectFixture();
        var forms = new List<ProposalCompareExports.FormSpec>
        {
            RowSpec("shared-changed", Word("shared-changed", "analysed", [AnalysisOf(Sig(1))]),
                Word("shared-changed", "analysed", [AnalysisOf(Sig(1))]), ws: "ws1"),
            RowSpec("shared-changed", Word("shared-changed", "analysed", [AnalysisOf(Sig(2))]),
                Word("shared-changed", "no-analysis", []), ws: "ws2"),
            RowSpec("shared-same", Word("shared-same", "analysed", [AnalysisOf(Sig(3))]),
                Word("shared-same", "analysed", [AnalysisOf(Sig(3))]), ws: "ws1"),
            RowSpec("shared-same", Word("shared-same", "analysed", [AnalysisOf(Sig(3))]),
                Word("shared-same", "analysed", [AnalysisOf(Sig(3))]), ws: "ws2"),
            RowSpec("shared-rejected", Word("shared-rejected", "skipped", [], invalidShape: true),
                Word("shared-rejected", "skipped", [], invalidShape: true), ws: "ws1"),
            RowSpec("shared-rejected", Word("shared-rejected", "analysed", [AnalysisOf(Sig(4))]),
                Word("shared-rejected", "no-analysis", []), ws: "ws2"),
        };

        var proposal = Publish(fixture.Project, forms);
        var expectations = new TrialExpectations(MaxDoubledFrac: 0);

        var fast = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: false);
        var full = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: true);

        AssertParity(fast, full);
        Assert.True(fast.Reads.RecordsDeserialized < full.Reads.RecordsDeserialized,
            $"Expected fast path ({fast.Reads.RecordsDeserialized}) to decode fewer words than full decode ({full.Reads.RecordsDeserialized}).");
    }

    [Fact]
    public void FastPathMatchesFullDecodeOnLayeredAndMultiAssessmentPrecedence()
    {
        using var fixture = new SqliteProjectFixture();
        const string jobId = "job/fast-layered-precedence";
        var proposalId = CanonicalId.Mint("proposal/").Value;

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
            var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
                null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);

            var words = new[] { "complete-then-capped", "capped-then-complete", "both-complete", "unchanged-base", "doubled-delta" };
            var planned = words.Select((w, i) => new ReviewPlannedCase("case/" + i, "key/" + w, w, "ws", null, [], [])).ToArray();
            var assessments = new AssessmentRepository(database);
            void Measure(string id, string? baseId, params AssessedWord[] rows)
            {
                var rowWords = rows.Select(row => row.Word).ToArray();
                assessments.Record(ProposalCompareExports.NewTestAssessment(id, baseId, baselineJson,
                    ScopeCodec.Write(new StoredScope.Trial("words", rowWords, [AssessmentKind.Coverage],
                        TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                    Selection.Create("words", rowWords), invocation with { InvocationId = "inv/" + id }, rows));
            }

            AssessedWord[] b1 =
            [
                Word("complete-then-capped", "analysed", [AnalysisOf(Sig(1))]),
                Word("capped-then-complete", "capped", [], capped: true),
                Word("both-complete", "analysed", [AnalysisOf(Sig(2))]),
                Word("unchanged-base", "analysed", [AnalysisOf(Sig(3))]),
                Word("doubled-delta", "analysed", [AnalysisOf(Sig(4))]),
            ];
            AssessedWord[] b2 =
            [
                Word("complete-then-capped", "capped", [], capped: true),
                Word("capped-then-complete", "analysed", [AnalysisOf(Sig(10))]),
                Word("both-complete", "analysed", [AnalysisOf(Sig(20))]),
            ];
            AssessedWord[] after =
            [
                Word("complete-then-capped", "analysed", [AnalysisOf(Sig(1))]),
                Word("capped-then-complete", "analysed", [AnalysisOf(Sig(10))]),
                Word("both-complete", "analysed", [AnalysisOf(Sig(20))]),
                Word("unchanged-base", "analysed", [AnalysisOf(Sig(3))]),
                Word("doubled-delta", "analysed", [AnalysisOf(Sig(4)), AnalysisOf(Sig(5))]),
            ];

            Measure("a/b1", null, b1);
            Measure("a/b2", null, b2);
            // Save after as a delta layer standing on a/b1.
            Measure("a/after", "a/b1", after);

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["a/b1", "a/b2"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("ws", [], ["a/b1", "a/b2"])],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "a/after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("ws", [], ["a/after"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }

            TrialReviewObservation[] Obs(params AssessedWord[][] sets)
            {
                var best = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
                foreach (var set in sets)
                    foreach (var row in set)
                        if (!best.TryGetValue(row.Word, out var held) || TrialReviewEvidence.OutranksWord(row, held))
                            best[row.Word] = row;
                return [.. planned.Select(item =>
                {
                    var row = best[item.Word];
                    return new TrialReviewObservation(item.CaseKey, item.Word, row.Outcome, row.Morphology);
                })];
            }
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, Obs(b1, b2), Obs(after), [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var expectations = new TrialExpectations(MaxDoubledFrac: 0);
        var fast = RunCheck(fixture.Project, proposalId, expectations, forceFullDecode: false);
        var full = RunCheck(fixture.Project, proposalId, expectations, forceFullDecode: true);

        AssertParity(fast, full);
        Assert.Equal(0, fast.Check.Value!.Counts.Unmeasured);
        Assert.Equal(1, fast.Check.Value.Counts.Doubled);
        Assert.Equal(["doubled-delta"], fast.Check.Value.Expectations!.DoubledWords);
        Assert.True(fast.Reads.RecordsDeserialized < full.Reads.RecordsDeserialized,
            $"Expected fast path ({fast.Reads.RecordsDeserialized}) < full decode ({full.Reads.RecordsDeserialized}).");
        output.WriteLine($"LayeredPrecedence deserialized: full={full.Reads.RecordsDeserialized}, fast={fast.Reads.RecordsDeserialized}");
    }

    [Fact]
    public void SyntheticLargeTrialBenchmarkAndParity()
    {
        var totalWords = int.TryParse(Environment.GetEnvironmentVariable("MOTIF_2151_BENCH_WORDS"), out var configured)
            ? configured : 2000;
        const int doubledCount = 20;
        const int changedCount = 30;
        const int lostCount = 10;
        const int gainedCount = 10;

        using var fixture = new ReviewAcceptanceFixture();
        var forms = new List<ProposalCompareExports.FormSpec>(totalWords);
        for (var i = 0; i < totalWords; i++)
        {
            var word = $"w{i:D6}";
            if (i < doubledCount)
                forms.Add(RowSpec(word, Word(word, "analysed", [AnalysisOf(Sig(1 + (i % 50)))]),
                    Word(word, "analysed", [AnalysisOf(Sig(1 + (i % 50))), AnalysisOf(Sig(500 + i))])));
            else if (i < doubledCount + changedCount)
                forms.Add(RowSpec(word, Word(word, "analysed", [AnalysisOf(Sig(1 + (i % 50)))]),
                    Word(word, "analysed", [AnalysisOf(Sig(1000 + i))])));
            else if (i < doubledCount + changedCount + lostCount)
                forms.Add(RowSpec(word, Word(word, "analysed", [AnalysisOf(Sig(1 + (i % 50)))]),
                    Word(word, "no-analysis", [])));
            else if (i < doubledCount + changedCount + lostCount + gainedCount)
                forms.Add(RowSpec(word, Word(word, "no-analysis", []),
                    Word(word, "analysed", [AnalysisOf(Sig(2000 + i))])));
            else
            {
                var s1 = MultiMorphSig(1 + (i % 50));
                var s2 = MultiMorphSig(201 + (i % 50));
                forms.Add(RowSpec(word, Word(word, "analysed", [AnalysisOf(s1), AnalysisOf(s2)]),
                    Word(word, "analysed", [AnalysisOf(s1), AnalysisOf(s2)], elapsedMs: 15 + (i % 7))));
            }
        }

        var proposal = Publish(fixture.Project, forms);
        var jobId = ProjectStoreCommand.ReadExisting(fixture.Project, CommandOutcome<string>.Success(""), (database, located) =>
            CommandOutcome<string>.Success(Trials.JobsFor(database, located, CanonicalId.Parse(proposal)).First().JobId)).Value!;
        var expectations = new TrialExpectations(MaxDoubledFrac: 0);

        // Warm once to page SQLite cache consistently.
        _ = RunCheckOnly(fixture.Project, jobId, expectations, forceFullDecode: false);

        var proc = Process.GetCurrentProcess();
        var fullMemStart = GC.GetTotalAllocatedBytes(precise: true);
        var fullCpuStart = proc.TotalProcessorTime;
        var fullWall = Stopwatch.StartNew();
        var fullCheck = RunCheckOnly(fixture.Project, jobId, expectations, forceFullDecode: true);
        fullWall.Stop();
        var fullCpuMs = (proc.TotalProcessorTime - fullCpuStart).TotalMilliseconds;
        var fullAllocMb = (GC.GetTotalAllocatedBytes(precise: true) - fullMemStart) / (1024.0 * 1024.0);

        var fastMemStart = GC.GetTotalAllocatedBytes(precise: true);
        var fastCpuStart = proc.TotalProcessorTime;
        var fastWall = Stopwatch.StartNew();
        var fastCheck = RunCheckOnly(fixture.Project, jobId, expectations, forceFullDecode: false);
        fastWall.Stop();
        var fastCpuMs = (proc.TotalProcessorTime - fastCpuStart).TotalMilliseconds;
        var fastAllocMb = (GC.GetTotalAllocatedBytes(precise: true) - fastMemStart) / (1024.0 * 1024.0);

        var full = (fullCheck.Check, CommandOutcome<AlertRead>.Success(new AlertRead(null, null)), fullCheck.Reads);
        var fast = (fastCheck.Check, CommandOutcome<AlertRead>.Success(new AlertRead(null, null)), fastCheck.Reads);

        output.WriteLine(
            $"BENCH words={totalWords} diff={doubledCount + changedCount + lostCount + gainedCount} " +
            $"full: wall={fullWall.ElapsedMilliseconds}ms cpu={fullCpuMs:F1}ms alloc={fullAllocMb:F1}MB decoded={full.Reads.RecordsDeserialized} | " +
            $"fast: wall={fastWall.ElapsedMilliseconds}ms cpu={fastCpuMs:F1}ms alloc={fastAllocMb:F1}MB decoded={fast.Reads.RecordsDeserialized}");

        AssertParity(fast, full);
        Assert.Equal(doubledCount, fast.Check.Value!.Expectations!.Doubled);
        Assert.Equal(changedCount, fast.Check.Value.Counts.Changed);
        Assert.Equal(lostCount, fast.Check.Value.Counts.Lost);
        Assert.Equal(gainedCount, fast.Check.Value.Counts.Gained);
        Assert.True(fast.Reads.RecordsDeserialized < full.Reads.RecordsDeserialized / 10,
            $"Expected fast path ({fast.Reads.RecordsDeserialized}) < 10% of full decode ({full.Reads.RecordsDeserialized}).");
    }

    [Fact]
    public void FastPathTreatsDispatchedButMissingBeforeRowAsUnmeasured()
    {
        using var fixture = new SqliteProjectFixture();
        const string jobId = "job/fast-dispatched-missing";
        var proposalId = CanonicalId.Mint("proposal/").Value;

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
            var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
                null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);

            var allWords = new[] { "present-same", "dispatched-missing", "dispatched-missing-screened" };
            var planned = allWords.Select((w, i) => new ReviewPlannedCase("case/" + i, "key/" + w, w, "ws", null, [], [])).ToArray();
            var assessments = new AssessmentRepository(database);
            void Measure(string id, params AssessedWord[] rows)
            {
                var rowWords = rows.Select(row => row.Word).ToArray();
                assessments.Record(ProposalCompareExports.NewTestAssessment(id, null, baselineJson,
                    ScopeCodec.Write(new StoredScope.Trial("words", rowWords, [AssessmentKind.Coverage],
                        TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                    Selection.Create("words", rowWords), invocation with { InvocationId = "inv/" + id }, rows));
            }

            // Before assessment holds only present-same; the two dispatched-missing words were never saved.
            AssessedWord[] beforeRows = [Word("present-same", "analysed", [AnalysisOf(Sig(1))])];
            AssessedWord[] afterRows =
            [
                Word("present-same", "analysed", [AnalysisOf(Sig(1))]),
                Word("dispatched-missing", "no-analysis", []),
                Word("dispatched-missing-screened", "no-analysis", [], screened: true),
            ];
            Measure("a/dm-before", beforeRows);
            Measure("a/dm-after", afterRows);

            var dispatchDigest = JobWordLists.Store(database, allWords);
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["a/dm-before"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("ws", [], ["a/dm-before"])],
                ReviewBeforeDispatches = [new TrialBeforeDispatch("ws", parserSha, dispatchDigest)],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "a/dm-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("ws", [], ["a/dm-after"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }

            TrialReviewObservation[] Obs(AssessedWord[] rows) => [.. planned.Select(item =>
            {
                var row = rows.FirstOrDefault(r => r.Word == item.Word);
                return new TrialReviewObservation(item.CaseKey, item.Word, row?.Outcome ?? "not-measured", row?.Morphology);
            })];
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, Obs(beforeRows), Obs(afterRows), [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var expectations = new TrialExpectations(MaxDoubledFrac: 0);
        var fast = RunCheck(fixture.Project, proposalId, expectations, forceFullDecode: false);
        var full = RunCheck(fixture.Project, proposalId, expectations, forceFullDecode: true);

        AssertParity(fast, full);
        Assert.Equal(2, fast.Check.Value!.Counts.Unmeasured);
        Assert.Contains("form-unfinished", fast.Check.Value.Limitations);
        Assert.Equal(ReadingExpectationStates.Unmeasured, fast.Check.Value.Expectations!.State);
    }

    [Fact]
    public void FastPathMatchesFullDecodeOnMixedInventoryRejectedDuplicatesAndScreened()
    {
        using var fixture = new SqliteProjectFixture();
        DeclareGate(fixture.Project, ("gate", "regression", ["\u00e9", "screened-same"]));
        var forms = new List<ProposalCompareExports.FormSpec>
        {
            // NFD sorts before NFC (rejected then normal); InventoryGap must keep it segmented.
            RowSpec("e\u0301", Word("e\u0301", "skipped", [], invalidShape: true),
                Word("e\u0301", "skipped", [], invalidShape: true)),
            RowSpec("\u00e9", Word("\u00e9", "no-analysis", []), Word("\u00e9", "no-analysis", [])),
            RowSpec("screened-same", Word("screened-same", "no-analysis", [], screened: true),
                Word("screened-same", "no-analysis", [], screened: true)),
            RowSpec("screened-gained", Word("screened-gained", "no-analysis", [], screened: true),
                Word("screened-gained", "analysed", [AnalysisOf(Sig(1))])),
            RowSpec("unchanged-normal", Word("unchanged-normal", "analysed", [AnalysisOf(Sig(2))]),
                Word("unchanged-normal", "analysed", [AnalysisOf(Sig(2))])),
        };

        var proposal = Publish(fixture.Project, forms);
        var expectations = new TrialExpectations(MaxDoubledFrac: 0);

        var fast = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: false);
        var full = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: true);

        AssertParity(fast, full);
        Assert.NotEqual(ReadingExpectationStates.Unmeasured, fast.Check.Value!.Expectations!.State);
        Assert.Equal(1, fast.Check.Value.Counts.Gained);
        Assert.True(fast.Reads.RecordsDeserialized < full.Reads.RecordsDeserialized,
            $"Expected fast path ({fast.Reads.RecordsDeserialized}) < full decode ({full.Reads.RecordsDeserialized}).");
    }

    [Fact]
    public void FastPathMatchesFullDecodeOnPatternBeforeHydration()
    {
        static Guid G(int value) => new(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);
        static ReadingMorpheme PatternMorph(int msa, bool stem) =>
            new(Id(msa + 1000), Id(900001), [], ReadingSenseStatus.Resolved, Id(msa), Id(msa + 2000), null, stem, null, []);
        static ReadingSignature PatternReading(params int[] affixes) =>
            new([PatternMorph(1, true), .. affixes.Select(msa => PatternMorph(msa, false))]);

        var r1 = PatternReading(10);
        var r2 = PatternReading(20);
        var pattern = new GdrPattern(G(77), G(5000), "Ambiguity: pair",
            new GuidePatternBlock("person", "person", DateTimeOffset.UnixEpoch, null, null, null, "c1:0", "c1:0", []),
            [
                new GdrPatternForm(G(771), "f0", [G(10)], null, []),
                new GdrPatternForm(G(772), "f1", [G(20)], null, []),
            ], GdrPattern.Ok, []);
        var matcher = GuidePatternMatcher.Of([pattern]);

        using var fixture = new ReviewAcceptanceFixture();
        var forms = new List<ProposalCompareExports.FormSpec>
        {
            // Doubled candidate triggers AmbiguityPatternCover; unchanged-two must hydrate for PatternBefore.
            RowSpec("doubled-pair", Word("doubled-pair", "analysed", [AnalysisOf(r1)]),
                Word("doubled-pair", "analysed", [AnalysisOf(r1), AnalysisOf(r2)])),
            RowSpec("unchanged-two", Word("unchanged-two", "analysed", [AnalysisOf(r1), AnalysisOf(r2)]),
                Word("unchanged-two", "analysed", [AnalysisOf(r1), AnalysisOf(r2)])),
            // Single-reading unchanged words must NOT be hydrated for PatternBefore.
            RowSpec("unchanged-one-a", Word("unchanged-one-a", "analysed", [AnalysisOf(r1)]),
                Word("unchanged-one-a", "analysed", [AnalysisOf(r1)])),
            RowSpec("unchanged-one-b", Word("unchanged-one-b", "analysed", [AnalysisOf(r2)]),
                Word("unchanged-one-b", "analysed", [AnalysisOf(r2)])),
            RowSpec("unchanged-zero", Word("unchanged-zero", "no-analysis", []),
                Word("unchanged-zero", "no-analysis", [])),
        };
        var proposal = Publish(fixture.Project, forms);
        var expectations = new TrialExpectations(MaxDoubled: 0);

        var prevPatterns = SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.PatternsForTests.Value;
        SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.PatternsForTests.Value = matcher;
        try
        {
            var fast = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: false);
            var full = RunCheck(fixture.Project, proposal, expectations, forceFullDecode: true);

            AssertParity(fast, full);
            var row = Assert.Single(fast.Check.Value!.Expectations!.Patterns!);
            Assert.Equal(1, row.Before);
            Assert.True(fast.Reads.RecordsDeserialized < full.Reads.RecordsDeserialized,
                $"Expected fast path ({fast.Reads.RecordsDeserialized}) < full decode ({full.Reads.RecordsDeserialized}).");
        }
        finally
        {
            SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.PatternsForTests.Value = prevPatterns;
        }
    }

    [Fact]
    public void InspectReadingsHandlesMultiByteLeb128Varints()
    {
        static void Put(MemoryStream stream, ulong value)
        {
            for (; value >= 0x80; value >>= 7) stream.WriteByte((byte)(value | 0x80));
            stream.WriteByte((byte)value);
        }

        // 130 readings (2-byte count), 3-byte morph IDs, NotCounted (8), Unidentified (16).
        using var stream = new MemoryStream();
        const int totalReadings = 130;
        Put(stream, totalReadings);
        for (var i = 0; i < totalReadings; i++)
        {
            var flags = i == 0 ? 8 : i == 1 ? 16 : 0; // 1 NotCounted, 1 Unidentified, 128 Identified
            Put(stream, (ulong)flags);
            Put(stream, 2);
            Put(stream, (ulong)(20000 + i));
            Put(stream, (ulong)(300 + i));
        }

        var (counted, hasUnidentified) = WordLayers.InspectReadings(stream.ToArray());
        Assert.Equal(129, counted);
        Assert.True(hasUnidentified);

        using var identifiedOnly = new MemoryStream();
        Put(identifiedOnly, totalReadings);
        for (var i = 0; i < totalReadings; i++)
        {
            Put(identifiedOnly, i < 2 ? 8UL : 0UL);
            Put(identifiedOnly, 1);
            Put(identifiedOnly, (ulong)(50000 + i));
        }
        Assert.Equal((128, false), WordLayers.InspectReadings(identifiedOnly.ToArray()));
    }

    [Fact]
    public void FastPathMatchesFullDecodeWithChangedOnlyAndEmptyReadRaw()
    {
        using var fixture = new SqliteProjectFixture();
        var forms = new List<ProposalCompareExports.FormSpec>
        {
            RowSpec("same-1", Word("same-1", "analysed", [AnalysisOf(Sig(1))]), Word("same-1", "analysed", [AnalysisOf(Sig(1))])),
            RowSpec("same-2", Word("same-2", "no-analysis", []), Word("same-2", "no-analysis", [])),
            RowSpec("changed", Word("changed", "analysed", [AnalysisOf(Sig(2))]), Word("changed", "analysed", [AnalysisOf(Sig(3))])),
            RowSpec("doubled", Word("doubled", "analysed", [AnalysisOf(Sig(4))]),
                Word("doubled", "analysed", [AnalysisOf(Sig(4)), AnalysisOf(Sig(5))])),
        };
        var proposal = Publish(fixture.Project, forms);
        var jobId = ProjectStoreCommand.ReadExisting(fixture.Project, CommandOutcome<string>.Success(""), (database, located) =>
        {
            var job = Trials.JobsFor(database, located, CanonicalId.Parse(proposal)).First();
            var beforeId = TrialJobInput.Parse(job.InputJson).ReviewBaselines!.First().AssessmentIds.First();
            using var scope = RepositoryReadCounters.BeginScope();
            var empty = new AssessmentRepository(database).ReadRawRows(beforeId, new HashSet<string>(StringComparer.Ordinal));
            Assert.Empty(empty);
            return CommandOutcome<string>.Success(job.JobId);
        }).Value!;

        string RunChangedOnly(bool forceFull)
        {
            var prev = TrialReadingDelta.ForceFullDecodeForTests.Value;
            TrialReadingDelta.ForceFullDecodeForTests.Value = forceFull;
            try
            {
                var result = TrialReadingDelta.ReadMeasured(fixture.Project, jobId, new ManifestOptions(AliasCreated: false),
                    needCauses: false, beforeIsBaseline: false, patterns: false,
                    measure => CommandOutcome<string>.Success(JsonSerializer.Serialize(new
                    {
                        measure.Measured.Counts,
                        Forms = measure.Measured.Forms.Select(f => new { f.Word, f.BeforeCount, f.AfterCount, f.Classes }),
                    }, ReviewJson.Options)),
                    changedOnly: true);
                Assert.True(result.Succeeded, result.Refusal?.Message);
                return result.Value!;
            }
            finally { TrialReadingDelta.ForceFullDecodeForTests.Value = prev; }
        }

        Assert.Equal(RunChangedOnly(forceFull: true), RunChangedOnly(forceFull: false));
    }
}
